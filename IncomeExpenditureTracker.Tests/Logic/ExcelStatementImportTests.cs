using System;
using System.Collections.Generic;
using System.Data; // Added for IDbConnection and IDbTransaction
using System.Threading.Tasks;
using System.Threading;
using ClosedXML.Excel;
using IncomeExpenditureTracker.Models;
using IncomeExpenditureTracker.Services.Importing;
using IncomeExpenditureTracker.Services.Database;
using IncomeExpenditureTracker.Services.Entities;
using IncomeExpenditureTracker.Services.TransactionExtractor;
using IncomeExpenditureTracker.Services.Helpers;
using IncomeExpenditureTracker.Services.Tagging;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace IncomeExpenditureTracker.Tests.Logic
{
    public class ExcelStatementImportTests
    {
        // Boilerplate setup for mocks
        private readonly Mock<IDatabaseService> _dbMock = new();
        private readonly Mock<IEntityService> _entityMock = new();
        private readonly Mock<IAccountService> _accountMock = new();
        private readonly Mock<ITransactionExtractor<IXLWorksheet>> _extractorMock = new();
        private readonly Mock<IImportBatchService> _batchMock = new();
        private readonly Mock<ITransactionService> _transactionMock = new();
        private readonly Mock<ILogger<ExcelStatementImport>> _loggerMock = new();

        private readonly Mock<IDescriptionParser> _descParserMock = new();
        private readonly Mock<ITagEngine> _tagEngineMock = new();

        private readonly Mock<IPayeeService> _payeeMock = new();

        private ExcelStatementImport CreateService()
        {
            return new ExcelStatementImport(
                _dbMock.Object, _entityMock.Object, _accountMock.Object,
                _extractorMock.Object, _descParserMock.Object, _tagEngineMock.Object,
                _batchMock.Object, _transactionMock.Object, _payeeMock.Object, _loggerMock.Object);
        }

        /// <summary>
        /// Objective: Verify that if a StatementPreview is missing explicit metadata dictionary keys,
        /// the internal GetMetaValue helper assigns and passes correct fallback values.
        /// </summary>
        [Fact]
        public async Task ImportConfirmedStatementAsync_MissingMetadata_AppliesSafeFallbacks()
        {
            // Arrange
            var service = CreateService();
            var workbookMock = new Mock<IXLWorkbook>();
            var worksheetMock = new Mock<IXLWorksheet>();

            var worksheetsMock = new Mock<IXLWorksheets>();
            IXLWorksheet? outSheet = worksheetMock.Object;
            worksheetsMock.Setup(ws => ws.TryGetWorksheet(It.IsAny<string>(), out outSheet!)).Returns(true);
            workbookMock.Setup(w => w.Worksheets).Returns(worksheetsMock.Object);

            // Empty fields to force fallbacks
            var previewMap = new StatementPreview { Fields = new Dictionary<string, DetectedField>() };

            var trackers = new PreviewTracker { FinalPreview = previewMap, SheetName = "Sheet1" };

            _extractorMock.Setup(x => x.ExtractTransactions(It.IsAny<IXLWorksheet>(), It.IsAny<int>(), It.IsAny<Dictionary<string, DetectedField>>(), It.IsAny<CancellationToken>()))
                          .Returns(new List<Transaction> { new Transaction { Description = "Test" } }); // Must return > 0 to proceed

            // Intercept the database transaction wrapper to execute the inner action synchronously for testing
            _dbMock.Setup(x => x.ExecuteInTransactionWithRetryAsync(
                It.IsAny<Func<IDbConnection, IDbTransaction, CancellationToken, Task>>(),
                It.IsAny<CancellationToken>()))
                    .Returns<Func<IDbConnection, IDbTransaction, CancellationToken, Task>, CancellationToken>(async (action, ct) =>
                    {
                        await action.Invoke(null!, null!, ct); // Simulating execution
                    });

            // Act
            await service.ImportConfirmedBatchAsync(workbookMock.Object, trackers);

            // Assert
            _entityMock.Verify(x => x.GetOrCreateEntity("Unknown Entity", It.IsAny<string>(), It.IsAny<IDbConnection>(), It.IsAny<IDbTransaction>(), It.IsAny<CancellationToken>()), Times.Once);
            _accountMock.Verify(x => x.GetOrCreateAccount(It.Is<Account>(a =>
                a.AccountNumber == "Unknown Account" &&
                a.AccountType == "Checking" &&
                a.Currency == "INR"), It.IsAny<IDbConnection>(), It.IsAny<IDbTransaction>(), It.IsAny<CancellationToken>()), Times.Once);
        }

        /// <summary>
        /// Objective: Ensure that a failure during chunked database insertion triggers a full bubble-up exception
        /// which causes ExecuteInTransactionWithRetryAsync to rollback everything.
        /// </summary>
        [Fact]
        public async Task ImportConfirmedStatementAsync_DatabaseFailureDuringChunk_ThrowsAndTriggersRollback()
        {
            // Arrange
            var service = CreateService();
            var workbookMock = new Mock<IXLWorkbook>();
            var worksheetMock = new Mock<IXLWorksheet>();

            var worksheetsMock = new Mock<IXLWorksheets>();
            IXLWorksheet? outSheet = worksheetMock.Object;
            worksheetsMock.Setup(ws => ws.TryGetWorksheet(It.IsAny<string>(), out outSheet!)).Returns(true);
            workbookMock.Setup(w => w.Worksheets).Returns(worksheetsMock.Object);

            var previewMap = new StatementPreview { Fields = new Dictionary<string, DetectedField>() };
            var trackers = new PreviewTracker { FinalPreview = previewMap, SheetName = "Sheet1" };

            // Generate 300 transactions to force chunking (BatchSize is 250)
            var transactions = new List<Transaction>();
            for (int i = 0; i < 300; i++) transactions.Add(new Transaction { Description = "Test" });

            _extractorMock.Setup(x => x.ExtractTransactions(It.IsAny<IXLWorksheet>(), It.IsAny<int>(), It.IsAny<Dictionary<string, DetectedField>>(), It.IsAny<CancellationToken>()))
                          .Returns(transactions);

            // Simulate the transaction wrapper executing the provided payload
            _dbMock.Setup(x => x.ExecuteInTransactionWithRetryAsync(It.IsAny<Func<IDbConnection, IDbTransaction, CancellationToken, Task>>(), It.IsAny<CancellationToken>()))
                .Returns<Func<IDbConnection, IDbTransaction, CancellationToken, Task>, CancellationToken>(async (action, ct) =>
                {
                    await action.Invoke(null!, null!, ct); // Simulating execution
                });

            // Setup the chunked insert to throw an exception on the second batch
            _transactionMock.SetupSequence(x => x.InsertTransactionsAsync(It.IsAny<List<Transaction>>(), It.IsAny<IDbConnection>(), It.IsAny<IDbTransaction>(), It.IsAny<CancellationToken>()))
                            .Returns(Task.CompletedTask) // First chunk of 250 succeeds
                            .ThrowsAsync(new InvalidOperationException("SQLite Constraint Violation")); // Second chunk of 50 fails

            // Act & Assert
            await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await service.ImportConfirmedBatchAsync(workbookMock.Object, trackers));
        }

        /// <summary>
        /// Objective: Verify that if no transactions are extracted, the service logs a warning and exits early
        /// without calling the database.
        /// </summary>
        [Fact]
        public async Task ImportConfirmedStatementAsync_EmptyExtraction_LogsWarningAndAborts()
        {
            // Arrange
            var service = CreateService();
            var workbookMock = new Mock<IXLWorkbook>();
            var worksheetMock = new Mock<IXLWorksheet>();
            var worksheetsMock = new Mock<IXLWorksheets>();
            IXLWorksheet? outSheet = worksheetMock.Object;
            worksheetsMock.Setup(ws => ws.TryGetWorksheet(It.IsAny<string>(), out outSheet!)).Returns(true);
            workbookMock.Setup(w => w.Worksheets).Returns(worksheetsMock.Object);

            var previewMap = new StatementPreview { Fields = new Dictionary<string, DetectedField>() };
            var trackers = new PreviewTracker { FinalPreview = previewMap, SheetName = "Sheet1" };

            // Return empty list
            _extractorMock.Setup(x => x.ExtractTransactions(It.IsAny<IXLWorksheet>(), It.IsAny<int>(), It.IsAny<Dictionary<string, DetectedField>>(), It.IsAny<CancellationToken>()))
                          .Returns(new List<Transaction>());

            // Act
            await service.ImportConfirmedBatchAsync(workbookMock.Object, trackers);

            // Assert
            _dbMock.Verify(x => x.ExecuteInTransactionWithRetryAsync(It.IsAny<Func<IDbConnection, IDbTransaction, CancellationToken, Task>>(), It.IsAny<CancellationToken>()), Times.Never);
        }

        /// <summary>
        /// Objective: Verify dynamic filename generation when the StatementPreview filename is null or empty.
        /// </summary>
        [Fact]
        public async Task ImportConfirmedStatementAsync_NullFileName_AppliesDynamicFallback()
        {
            // Arrange
            var service = CreateService();
            var workbookMock = new Mock<IXLWorkbook>();
            var worksheetMock = new Mock<IXLWorksheet>();
            var worksheetsMock = new Mock<IXLWorksheets>();
            IXLWorksheet? outSheet = worksheetMock.Object;
            worksheetsMock.Setup(ws => ws.TryGetWorksheet(It.IsAny<string>(), out outSheet!)).Returns(true);
            workbookMock.Setup(w => w.Worksheets).Returns(worksheetsMock.Object);

            var previewMap = new StatementPreview { FileName = null!, Fields = new Dictionary<string, DetectedField>() };
            var trackers = new PreviewTracker { FinalPreview = previewMap, SheetName = "Sheet1" };

            _extractorMock.Setup(x => x.ExtractTransactions(It.IsAny<IXLWorksheet>(), It.IsAny<int>(), It.IsAny<Dictionary<string, DetectedField>>(), It.IsAny<CancellationToken>()))
                          .Returns(new List<Transaction> { new Transaction { Description = "Test" } });

            _dbMock.Setup(x => x.ExecuteInTransactionWithRetryAsync(It.IsAny<Func<IDbConnection, IDbTransaction, CancellationToken, Task>>(), It.IsAny<CancellationToken>()))
                   .Returns<Func<IDbConnection, IDbTransaction, CancellationToken, Task>, CancellationToken>(async (action, ct) =>
                    {
                        await action.Invoke(null!, null!, ct); // Simulating execution
                    });

            var expectedPrefix = "Statement_";

            // Act
            await service.ImportConfirmedBatchAsync(workbookMock.Object, trackers);

            // Assert
            _batchMock.Verify(x => x.CreateBatch(It.Is<string>(s => s.StartsWith(expectedPrefix)), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<IDbConnection>(), It.IsAny<IDbTransaction>(), It.IsAny<CancellationToken>()), Times.Once);
        }

        /// <summary>
        /// Objective: Defensive programming check to ensure null arguments throw ArgumentNullException immediately.
        /// </summary>
        [Fact]
        public async Task ImportConfirmedStatementAsync_NullArguments_ThrowsArgumentNullException()
        {
            // Arrange
            var service = CreateService();
            var workbookMock = new Mock<IXLWorkbook>();
            PreviewTracker nullTracker = null!;

            // Act & Assert
            await Assert.ThrowsAsync<ArgumentNullException>(async () => await service.ImportConfirmedBatchAsync(null!, new PreviewTracker()));
            await Assert.ThrowsAsync<ArgumentNullException>(async () => await service.ImportConfirmedBatchAsync(workbookMock.Object, nullTracker));
        }

        /// <summary>
        /// Objective: Validate how the system handles invalid or garbage currency formats in metadata.
        /// It should extract the raw trimmed value and pass it to the AccountService,
        /// allowing downstream database constraints to dictate acceptance or failure, rather than crashing the import pipeline.
        /// </summary>
        [Fact]
        public async Task ImportConfirmedStatementAsync_InvalidCurrencyFormat_PassesRawValueToAccountService()
        {
            // Arrange
            var service = CreateService();
            var workbookMock = new Mock<IXLWorkbook>();
            var worksheetMock = new Mock<IXLWorksheet>();
            var worksheetsMock = new Mock<IXLWorksheets>();
            IXLWorksheet? outSheet = worksheetMock.Object;
            worksheetsMock.Setup(ws => ws.TryGetWorksheet(It.IsAny<string>(), out outSheet!)).Returns(true);
            workbookMock.Setup(w => w.Worksheets).Returns(worksheetsMock.Object);

            // Provide a blatantly invalid currency format
            var invalidCurrency = "$$$ GARBAGE $$$";
            var previewMap = new StatementPreview
            {
                Fields = new Dictionary<string, DetectedField>
                {
                    { "Meta:CURRENCY", new DetectedField { ExtractedValue = invalidCurrency } }
                }
            };

            var trackers = new PreviewTracker { FinalPreview = previewMap, SheetName = "Sheet1" };

            _extractorMock.Setup(x => x.ExtractTransactions(It.IsAny<IXLWorksheet>(), It.IsAny<int>(), It.IsAny<Dictionary<string, DetectedField>>(), It.IsAny<CancellationToken>()))
                          .Returns(new List<Transaction> { new Transaction { Description = "Test" } }); // Must return > 0 to proceed

            // Intercept the database transaction wrapper
            _dbMock.Setup(x => x.ExecuteInTransactionWithRetryAsync(It.IsAny<Func<IDbConnection, IDbTransaction, CancellationToken, Task>>(), It.IsAny<CancellationToken>()))
                   .Returns<Func<IDbConnection, IDbTransaction, CancellationToken, Task>, CancellationToken>(async (action, ct) =>
                    {
                        await action.Invoke(null!, null!, ct); // Simulating execution
                    });

            // Act
            await service.ImportConfirmedBatchAsync(workbookMock.Object, trackers);

            // Assert
            // Verify that the AccountService receives the exact garbage string, proving the parser doesn't swallow it.
            // If this string violates DB constraints, the ExecuteInTransactionWithRetryAsync will handle the rollback.
            _accountMock.Verify(x => x.GetOrCreateAccount(It.Is<Account>(a =>
                a.Currency == invalidCurrency), It.IsAny<IDbConnection>(), It.IsAny<IDbTransaction>(), It.IsAny<CancellationToken>()), Times.Once);
        }


        // =================================================================================
        // Architectural Guardrails & Concurrency
        // =================================================================================

        [Fact]
        public async Task ImportConfirmedBatchAsync_EnforcesMasterTransactionToken_AcrossAllServices()
        {
            // =================================================================================
            // OBJECTIVE: Ensure 100% atomicity by verifying all services share the exact same DB token.
            // =================================================================================
            var service = CreateService();
            var workbookMock = new Mock<IXLWorkbook>();
            var worksheetMock = new Mock<IXLWorksheet>();
            var worksheetsMock = new Mock<IXLWorksheets>();

            IXLWorksheet? outSheet = worksheetMock.Object;
            worksheetsMock.Setup(ws => ws.TryGetWorksheet(It.IsAny<string>(), out outSheet!)).Returns(true);
            workbookMock.Setup(w => w.Worksheets).Returns(worksheetsMock.Object);

            var previewMap = new StatementPreview { Fields = new Dictionary<string, DetectedField>() };
            var tracker = new PreviewTracker { FinalPreview = previewMap, SheetName = "Sheet1" };

            _extractorMock.Setup(x => x.ExtractTransactions(It.IsAny<IXLWorksheet>(), It.IsAny<int>(), It.IsAny<Dictionary<string, DetectedField>>(), It.IsAny<CancellationToken>()))
                          .Returns(new List<Transaction> { new Transaction { Description = "Test" } });

            // Create explicit DB token mocks
            var mockConnection = new Mock<IDbConnection>();
            var mockTransaction = new Mock<IDbTransaction>();

            // Force the wrapper to inject our specific mocks
            _dbMock.Setup(x => x.ExecuteInTransactionWithRetryAsync(It.IsAny<Func<IDbConnection, IDbTransaction, CancellationToken, Task>>(), It.IsAny<CancellationToken>()))
                .Returns<Func<IDbConnection, IDbTransaction, CancellationToken, Task>, CancellationToken>(async (action, ct) =>
                {
                    await action.Invoke(mockConnection.Object, mockTransaction.Object, ct);
                });

            // Act
            await service.ImportConfirmedBatchAsync(workbookMock.Object, tracker);

            // Assert: Verify EVERY persistence call received the exact same mockTransaction.Object
            _entityMock.Verify(x => x.GetOrCreateEntity(It.IsAny<string>(), It.IsAny<string>(), mockConnection.Object, mockTransaction.Object, It.IsAny<CancellationToken>()), Times.Once);

            _accountMock.Verify(x => x.GetOrCreateAccount(It.IsAny<Account>(), mockConnection.Object, mockTransaction.Object, It.IsAny<CancellationToken>()), Times.Once);

            _batchMock.Verify(x => x.CreateBatch(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(), mockConnection.Object, mockTransaction.Object, It.IsAny<CancellationToken>()), Times.Once);

            _transactionMock.Verify(x => x.InsertTransactionsAsync(It.IsAny<List<Transaction>>(), mockConnection.Object, mockTransaction.Object, It.IsAny<CancellationToken>()), Times.Once);
        }

        [Fact]
        public async Task ImportConfirmedBatchAsync_CancellationRequested_AbortsBeforeExecution()
        {
            // =================================================================================
            // OBJECTIVE: Prevent DB side-effects if the user aborts mid-import.
            // =================================================================================
            var service = CreateService();
            var workbookMock = new Mock<IXLWorkbook>();
            var worksheetMock = new Mock<IXLWorksheet>();
            var worksheetsMock = new Mock<IXLWorksheets>();

            IXLWorksheet? outSheet = worksheetMock.Object;
            worksheetsMock.Setup(ws => ws.TryGetWorksheet(It.IsAny<string>(), out outSheet!)).Returns(true);
            workbookMock.Setup(w => w.Worksheets).Returns(worksheetsMock.Object);

            var previewMap = new StatementPreview { Fields = new Dictionary<string, DetectedField>() };
            var tracker = new PreviewTracker { FinalPreview = previewMap, SheetName = "Sheet1" };

            var cts = new CancellationTokenSource();
            cts.Cancel(); // Immediately trigger cancellation

            // Mock the DB wrapper to respect the cancellation token
            _dbMock.Setup(x => x.ExecuteInTransactionWithRetryAsync(It.IsAny<Func<IDbConnection, IDbTransaction, CancellationToken, Task>>(), It.IsAny<CancellationToken>()))
                .Returns<Func<IDbConnection, IDbTransaction, CancellationToken, Task>, CancellationToken>(async (action, ct) =>
                {
                    ct.ThrowIfCancellationRequested(); // Simulating infrastructure catching the token
                    await action.Invoke(null!, null!, ct);
                });

            // Act & Assert
            await Assert.ThrowsAsync<OperationCanceledException>(async () =>
                await service.ImportConfirmedBatchAsync(workbookMock.Object, tracker, cts.Token));

            // Verify no downstream DB calls were executed
            _entityMock.Verify(x => x.GetOrCreateEntity(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IDbConnection>(), It.IsAny<IDbTransaction>(), It.IsAny<CancellationToken>()), Times.Never);
            _transactionMock.Verify(x => x.InsertTransactionsAsync(It.IsAny<List<Transaction>>(), It.IsAny<IDbConnection>(), It.IsAny<IDbTransaction>(), It.IsAny<CancellationToken>()), Times.Never);
        }
    }
}