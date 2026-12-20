using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using IncomeExpenditureTracker.Models;
using IncomeExpenditureTracker.Services.Messaging;
using IncomeExpenditureTracker.Services.Orchestration;
using IncomeExpenditureTracker.UI.Shared;

namespace IncomeExpenditureTracker.UI.MasterData
{
    public partial class AccountFormViewModel : FormViewModelBase
    {
        private bool _hasExistingAccountNumber;
        private bool _hasExistingCardNumber;

        [ObservableProperty] private bool _isAccountNumberEnabled = true;
        [ObservableProperty] private bool _isCardNumberEnabled = true;

        // Dynamic watermarks: show masked stored value in Edit mode ("•••• 1234 (leave blank to keep)")
        [ObservableProperty] private string _accountNumberWatermark = "e.g., 1234567890";
        [ObservableProperty] private string _cardNumberWatermark = "e.g., 4532-XXXX-XXXX-1234";

        // --- AUTO-COMPLETE BINDINGS ---
        public RangeObservableCollection<string> AvailableEntities { get; } = new();
        public ObservableCollection<string> AvailableAccountTypes { get; } = new()
        {
            "Checking", "Savings", "Credit Card", "Cash", "Demat", "Loan", "FD", "RD"
        };
        public RangeObservableCollection<string> AvailableCurrencies { get; } = new();

        // --- FORM FIELDS ---
        private string _entityName = string.Empty;
        private string _accountType = string.Empty;
        [ObservableProperty] private string _currency = string.Empty;
        private string _creditLimit = string.Empty;

        private string _accountNumber = string.Empty;
        public string AccountNumber
        {
            get => _accountNumber;
            set
            {
                if (SetProperty(ref _accountNumber, value))
                {
                    if (!string.IsNullOrWhiteSpace(value))
                    {
                        IsCardNumberEnabled = false;
                        CardNumber = string.Empty;
                        CancelPropertyValidation(nameof(CardNumber));
                        ClearError(nameof(CardNumber));

                        var check = InputValidator.ValidateTaxonomyName(value, "Account Number", isRequired: true, maxLength: 50);
                        if (!check.IsValid)
                        {
                            CancelPropertyValidation(nameof(AccountNumber));
                            AddError(nameof(AccountNumber), check.ErrorMessage!);
                        }
                        else
                        {
                            ValidateUniqueAsync(DomainEntity.Account, nameof(AccountNumber), check.Value, "This Account Number is already registered.");
                        }
                    }
                    else
                    {
                        CancelPropertyValidation(nameof(AccountNumber));
                        ClearError(nameof(AccountNumber));
                        // In Edit mode for an existing account-number record, keep CardNumber disabled
                        IsCardNumberEnabled = !_hasExistingAccountNumber;
                    }

                    SaveCommand.NotifyCanExecuteChanged();
                }
            }
        }

        private string _cardNumber = string.Empty;
        public string CardNumber
        {
            get => _cardNumber;
            set
            {
                if (SetProperty(ref _cardNumber, value))
                {
                    if (!string.IsNullOrWhiteSpace(value))
                    {
                        IsAccountNumberEnabled = false;
                        AccountNumber = string.Empty;
                        CancelPropertyValidation(nameof(AccountNumber));
                        ClearError(nameof(AccountNumber));

                        var check = InputValidator.ValidateTaxonomyName(value, "Card Number", isRequired: true, maxLength: 50);
                        if (!check.IsValid)
                        {
                            CancelPropertyValidation(nameof(CardNumber));
                            AddError(nameof(CardNumber), check.ErrorMessage!);
                        }
                        else
                        {
                            ValidateUniqueAsync(DomainEntity.Account, nameof(CardNumber), check.Value, "This Card Number is already registered.");
                        }
                    }
                    else
                    {
                        CancelPropertyValidation(nameof(CardNumber));
                        ClearError(nameof(CardNumber));
                        IsAccountNumberEnabled = !_hasExistingCardNumber;
                    }

                    SaveCommand.NotifyCanExecuteChanged();
                }
            }
        }

        public string AccountType
        {
            get => _accountType;
            set
            {
                if (SetProperty(ref _accountType, value))
                {
                    var check = InputValidator.ValidateTaxonomyName(value, "Account Type", isRequired: false, maxLength: 40);
                    if (!check.IsValid) AddError(nameof(AccountType), check.ErrorMessage!);
                    else ClearError(nameof(AccountType));

                    SaveCommand.NotifyCanExecuteChanged();
                }
            }
        }

        public string EntityName
        {
            get => _entityName;
            set
            {
                if (SetProperty(ref _entityName, value))
                {
                    var check = InputValidator.ValidateTaxonomyName(value, "Institution", isRequired: false, maxLength: 60);
                    if (!check.IsValid) AddError(nameof(EntityName), check.ErrorMessage!);
                    else ClearError(nameof(EntityName));

                    SaveCommand.NotifyCanExecuteChanged();
                }
            }
        }

        public string CreditLimit
        {
            get => _creditLimit;
            set
            {
                if (SetProperty(ref _creditLimit, value))
                {
                    var check = InputValidator.ValidateDecimal(value, "Credit Limit", isRequired: false, min: 0m, allowZero: true);
                    if (!check.IsValid) AddError(nameof(CreditLimit), check.ErrorMessage!);
                    else ClearError(nameof(CreditLimit));

                    SaveCommand.NotifyCanExecuteChanged();
                }
            }
        }

        public AccountFormViewModel(IMasterDataOrchestrator orchestrator, IApplicationBroker broker, int? accountId = null)
            : base(orchestrator, broker, accountId)
        {
        }

        [RelayCommand]
        public Task InitializeAsync() => RunInitializeAsync(async ct =>
        {
            try
            {
                var currencyTask = Orchestrator.GetUserSettingsAsync("BaseCurrency", ViewToken);
                var entitiesTask = Orchestrator.GetAllEntitiesAsync(ViewToken);
                var displaysTask = IsUpdateMode
                    ? Orchestrator.GetAccountDisplaysAsync(ViewToken)
                    : Task.FromResult<System.Collections.Generic.IReadOnlyList<AccountDisplayDto>>(Array.Empty<AccountDisplayDto>());

                await Task.WhenAll(currencyTask, entitiesTask, displaysTask);

                var baseCurrency = currencyTask.Result ?? "INR";
                var entityNames = entitiesTask.Result
                    .Where(e => !string.IsNullOrWhiteSpace(e.Name))
                    .Select(e => e.Name)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(n => n)
                    .ToList();

                var existing = IsUpdateMode
                    ? displaysTask.Result.FirstOrDefault(a => a.Id == ExcludeId)
                    : null;

                RunOnUIThread(() =>
                {
                    AvailableCurrencies.ReplaceAll(new[] { baseCurrency });
                    Currency = !string.IsNullOrWhiteSpace(existing?.Currency) ? existing.Currency : baseCurrency;
                    AvailableEntities.ReplaceAll(entityNames);

                    if (existing != null)
                    {
                        _hasExistingAccountNumber = existing.HasAccountNumber;
                        _hasExistingCardNumber = existing.HasCardNumber;

                        // Never materialize raw numbers into TextBoxes; show masked hint as watermark instead.
                        _accountNumber = string.Empty;
                        _cardNumber = string.Empty;

                        if (_hasExistingAccountNumber && !string.IsNullOrWhiteSpace(existing.MaskedNumber))
                            AccountNumberWatermark = $"{existing.MaskedNumber} (leave blank to keep)";

                        if (_hasExistingCardNumber && !string.IsNullOrWhiteSpace(existing.MaskedNumber))
                            CardNumberWatermark = $"{existing.MaskedNumber} (leave blank to keep)";

                        IsAccountNumberEnabled = _hasExistingAccountNumber || !_hasExistingCardNumber;
                        IsCardNumberEnabled = _hasExistingCardNumber || !_hasExistingAccountNumber;

                        OnPropertyChanged(nameof(AccountNumber));
                        OnPropertyChanged(nameof(CardNumber));

                        EntityName = existing.InstitutionName == "Account" ? string.Empty : existing.InstitutionName;
                        AccountType = existing.AccountType ?? string.Empty;
                        CreditLimit = existing.CreditLimit ?? string.Empty;
                    }

                    SaveCommand.NotifyCanExecuteChanged();
                });
            }
            catch (OperationCanceledException) { /* Modal closed during init */ }
        }, "Account");

        // --- BASE CLASS OVERRIDES ---

        protected override bool CanSave()
        {
            bool hasTypedIdentifier = !string.IsNullOrWhiteSpace(AccountNumber) || !string.IsNullOrWhiteSpace(CardNumber);
            bool hasStoredIdentifier = IsUpdateMode && (_hasExistingAccountNumber || _hasExistingCardNumber);
            return hasTypedIdentifier || hasStoredIdentifier;
        }

        protected override async Task ExecuteSaveAsync(CancellationToken ct)
        {
            int? entityId = null;
            if (!string.IsNullOrWhiteSpace(EntityName))
            {
                entityId = await Orchestrator.GetOrCreateEntityAsync(EntityName.Trim(), null, ct);
            }

            var limitCheck = InputValidator.ValidateDecimal(CreditLimit, "Credit Limit", isRequired: false, min: 0m, allowZero: true);
            string? sanitizedCreditLimit = string.IsNullOrWhiteSpace(CreditLimit)
                ? (IsUpdateMode ? string.Empty : null)
                : limitCheck.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);

            // Passing null for untouched AccountNumber/CardNumber preserves existing DB values in UpdateAccount
            // and prevents UNIQUE(EntityId, AccountNumber) collisions on empty strings.
            var account = new Account
            {
                Id = ExcludeId ?? 0,
                AccountNumber = string.IsNullOrWhiteSpace(AccountNumber) ? null! : AccountNumber.Trim(),
                CardNumber = string.IsNullOrWhiteSpace(CardNumber) ? null! : CardNumber.Trim(),
                EntityId = entityId,
                Currency = string.IsNullOrWhiteSpace(Currency) ? "INR" : Currency.Trim(),
                EntityName = string.IsNullOrWhiteSpace(EntityName) ? null! : EntityName.Trim(),
                AccountType = string.IsNullOrWhiteSpace(AccountType) ? null! : AccountType.Trim(),
                CreditLimit = sanitizedCreditLimit!
            };

            // MasterDataOrchestrator already broadcasts EntityUpdatedMessage / EntitySavedMessage (masked).
            if (IsUpdateMode)
                await Orchestrator.UpdateAccountAsync(account, ct);
            else
                await Orchestrator.GetOrCreateAccountAsync(account, ct);
        }
    }
}