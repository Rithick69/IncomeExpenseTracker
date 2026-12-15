using System;
using IncomeExpenditureTracker.UI.Shared;
using Xunit;

namespace IncomeExpenditureTracker.Tests.Logic;

public class InputValidatorTests
{
    // =========================================================================
    // 1. ValidateText
    // =========================================================================

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   \t  ")]
    public void ValidateText_OptionalEmptyOrWhitespace_ReturnsSuccessWithEmptyString(string? input)
    {
        var result = InputValidator.ValidateText(input, "Memo", isRequired: false);

        Assert.True(result.IsValid);
        Assert.Equal(string.Empty, result.Value);
        Assert.Null(result.ErrorMessage);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void ValidateText_RequiredEmptyOrWhitespace_ReturnsFailure(string? input)
    {
        var result = InputValidator.ValidateText(input, "Memo", isRequired: true);

        Assert.False(result.IsValid);
        Assert.Equal("Memo is required.", result.ErrorMessage);
    }

    [Fact]
    public void ValidateText_TrimsSurroundingWhitespace()
    {
        var result = InputValidator.ValidateText("  Dinner with Rahul  ", "Memo");

        Assert.True(result.IsValid);
        Assert.Equal("Dinner with Rahul", result.Value);
    }

    [Theory]
    [InlineData("abc", 3, true)]
    [InlineData("ab", 3, false)]
    public void ValidateText_MinLengthBoundary_EnforcedOnTrimmedValue(string input, int minLength, bool expectedValid)
    {
        var result = InputValidator.ValidateText($"  {input}  ", "Notes", minLength: minLength);

        Assert.Equal(expectedValid, result.IsValid);
    }

    [Theory]
    [InlineData(10, 10, true)]
    [InlineData(11, 10, false)]
    public void ValidateText_MaxLengthBoundary_Enforced(int length, int maxLength, bool expectedValid)
    {
        var input = new string('a', length);
        var result = InputValidator.ValidateText(input, "Notes", maxLength: maxLength);

        Assert.Equal(expectedValid, result.IsValid);
    }

    [Theory]
    [InlineData("Line1\nLine2", false, false)]
    [InlineData("Line1\r\nLine2", false, false)]
    [InlineData("Col1\tCol2", false, false)]
    [InlineData("Line1\nLine2", true, true)]
    [InlineData("Line1\r\nLine2", true, true)]
    [InlineData("Col1\tCol2", true, true)]
    [InlineData("Null\0Byte", true, false)]
    [InlineData("Bell\u0007Char", true, false)]
    public void ValidateText_ControlCharacters_RespectsAllowNewlines(string input, bool allowNewlines, bool expectedValid)
    {
        var result = InputValidator.ValidateText(input, "Memo", allowNewlines: allowNewlines);

        Assert.Equal(expectedValid, result.IsValid);
    }

    // =========================================================================
    // 2. ValidateTaxonomyName & ValidateSearchQuery
    // =========================================================================

    [Theory]
    [InlineData("Food & Dining")]
    [InlineData("HDFC Bank (Savings) - Primary")]
    [InlineData("Rent/Utilities")]
    [InlineData("O'Reilly Media")]
    [InlineData("किराना")]
    public void ValidateTaxonomyName_ValidNames_ReturnSuccess(string input)
    {
        var result = InputValidator.ValidateTaxonomyName(input, "Tag", isRequired: true);

        Assert.True(result.IsValid);
        Assert.Equal(input, result.Value);
    }

    [Theory]
    [InlineData("Tag<script>")]
    [InlineData("Tag>1")]
    [InlineData("Tag{1}")]
    [InlineData("Tag}1")]
    [InlineData("Tag|Pipe")]
    [InlineData(@"Tag\Slash")]
    [InlineData("Tag^Caret")]
    [InlineData("Tag`Tick")]
    [InlineData("Line1\nLine2")]
    public void ValidateTaxonomyName_DisallowedSymbolsOrNewlines_ReturnFailure(string input)
    {
        var result = InputValidator.ValidateTaxonomyName(input, "Tag", isRequired: true);

        Assert.False(result.IsValid);
        Assert.NotNull(result.ErrorMessage);
    }

    [Fact]
    public void ValidateTaxonomyName_ExceedsDefaultMaxLength60_ReturnsFailure()
    {
        var result = InputValidator.ValidateTaxonomyName(new string('x', 61), "Payee", isRequired: true);

        Assert.False(result.IsValid);
    }

    [Theory]
    [InlineData("50% off_sale \\ test", true)]
    [InlineData("", true)]
    [InlineData("line1\nline2", false)]
    public void ValidateSearchQuery_AllowsWildcardsAndRejectsControlChars(string input, bool expectedValid)
    {
        var result = InputValidator.ValidateSearchQuery(input);

        Assert.Equal(expectedValid, result.IsValid);
    }

    [Fact]
    public void ValidateSearchQuery_ExceedsDefaultMaxLength100_ReturnsFailure()
    {
        var result = InputValidator.ValidateSearchQuery(new string('s', 101));

        Assert.False(result.IsValid);
    }

    // =========================================================================
    // 3. ValidateDecimal & ValidateInt
    // =========================================================================

    [Theory]
    [InlineData("0", true, 0)]
    [InlineData("125.50", true, 125.50)]
    [InlineData("1,234.56", true, 1234.56)]
    [InlineData("12.5000", true, 12.5)] // Trailing zeros normalized before scale check
    [InlineData("999999999999.99", true, 999999999999.99)]
    public void ValidateDecimal_ValidInputs_ReturnParsedDecimal(string input, bool allowZero, decimal expected)
    {
        var result = InputValidator.ValidateDecimal(input, "Amount", allowZero: allowZero);

        Assert.True(result.IsValid);
        Assert.Equal(expected, result.Value);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("abc")]
    [InlineData("12.34.56")]
    [InlineData("-1.00")]
    [InlineData("12.501")]
    [InlineData("1000000000000.00")]
    public void ValidateDecimal_InvalidInputs_ReturnFailure(string? input)
    {
        var result = InputValidator.ValidateDecimal(input, "Amount", isRequired: true);

        Assert.False(result.IsValid);
        Assert.NotNull(result.ErrorMessage);
    }

    [Fact]
    public void ValidateDecimal_OptionalEmpty_ReturnsZeroSuccess()
    {
        var result = InputValidator.ValidateDecimal("  ", "Amount", isRequired: false);

        Assert.True(result.IsValid);
        Assert.Equal(0m, result.Value);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("0.00")]
    public void ValidateDecimal_ZeroWhenDisallowed_ReturnsFailure(string input)
    {
        var result = InputValidator.ValidateDecimal(input, "Amount", allowZero: false);

        Assert.False(result.IsValid);
        Assert.Equal("Amount must be greater than 0.", result.ErrorMessage);
    }

    [Fact]
    public void ValidateDecimal_CustomPrecision_AllowsFourDecimalPlaces()
    {
        var valid = InputValidator.ValidateDecimal("7.1255", "Rate", maxDecimalPlaces: 4);
        var invalid = InputValidator.ValidateDecimal("7.12551", "Rate", maxDecimalPlaces: 4);

        Assert.True(valid.IsValid);
        Assert.Equal(7.1255m, valid.Value);
        Assert.False(invalid.IsValid);
    }

    [Theory]
    [InlineData("0", 0, 100, true, 0)]
    [InlineData("100", 0, 100, true, 100)]
    [InlineData("  42  ", 0, 100, true, 42)]
    [InlineData("-1", 0, 100, false, -1)]
    [InlineData("101", 0, 100, false, 101)]
    [InlineData("12.5", 0, 100, false, 0)]
    [InlineData("1,000", 0, 2000, false, 0)] // NumberStyles.Integer rejects grouping separators
    [InlineData("abc", 0, 100, false, 0)]
    public void ValidateInt_BoundariesAndFormat_Enforced(
        string input, int min, int max, bool expectedValid, int expectedValue)
    {
        var result = InputValidator.ValidateInt(input, "Tenure", isRequired: true, min: min, max: max);

        Assert.Equal(expectedValid, result.IsValid);
        if (expectedValid)
            Assert.Equal(expectedValue, result.Value);
    }

    [Fact]
    public void ValidateInt_OptionalEmpty_ReturnsZeroSuccess()
    {
        var result = InputValidator.ValidateInt("", "Tenure", isRequired: false);

        Assert.True(result.IsValid);
        Assert.Equal(0, result.Value);
    }

    // =========================================================================
    // 4. ValidateDebitCreditPair
    // =========================================================================

    [Theory]
    [InlineData(100, 0, true, true)]
    [InlineData(0, 250.50, true, true)]
    [InlineData(0, 0, false, true)]
    [InlineData(0, 0, true, false)]
    [InlineData(50, 50, true, false)]
    [InlineData(-10, 0, true, false)]
    [InlineData(0, -5, true, false)]
    public void ValidateDebitCreditPair_EnforcesSingleSidedNonNegativeRule(
        decimal debit, decimal credit, bool requireNonZero, bool expectedValid)
    {
        var result = InputValidator.ValidateDebitCreditPair(debit, credit, requireNonZero);

        Assert.Equal(expectedValid, result.IsValid);
    }

    // =========================================================================
    // 5. ValidateDate & ValidateDateRange
    // =========================================================================

    [Fact]
    public void ValidateDate_NullHandling_RespectsIsRequired()
    {
        var required = InputValidator.ValidateDate(null, "Date", isRequired: true);
        var optional = InputValidator.ValidateDate(null, "Date", isRequired: false);

        Assert.False(required.IsValid);
        Assert.True(optional.IsValid);
        Assert.Null(optional.Value);
    }

    [Fact]
    public void ValidateDate_DefaultBounds_Enforced()
    {
        var tooEarly = InputValidator.ValidateDate(new DateTimeOffset(1969, 12, 31, 0, 0, 0, TimeSpan.Zero), "Date");
        var exactMin = InputValidator.ValidateDate(InputValidator.DefaultMinFinancialDate, "Date");
        var tooLate = InputValidator.ValidateDate(DateTimeOffset.Now.AddYears(10).AddDays(2), "Date");

        Assert.False(tooEarly.IsValid);
        Assert.True(exactMin.IsValid);
        Assert.False(tooLate.IsValid);
    }

    [Fact]
    public void ValidateDate_CustomBounds_CompareByDateComponent()
    {
        var min = new DateTimeOffset(2025, 1, 1, 12, 0, 0, TimeSpan.Zero);
        var max = new DateTimeOffset(2025, 12, 31, 12, 0, 0, TimeSpan.Zero);

        var sameMinDayEarlierTime = InputValidator.ValidateDate(
            new DateTimeOffset(2025, 1, 1, 0, 1, 0, TimeSpan.Zero), "Date", minDate: min, maxDate: max);
        var sameMaxDayLaterTime = InputValidator.ValidateDate(
            new DateTimeOffset(2025, 12, 31, 23, 59, 0, TimeSpan.Zero), "Date", minDate: min, maxDate: max);
        var outOfRange = InputValidator.ValidateDate(
            new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), "Date", minDate: min, maxDate: max);

        Assert.True(sameMinDayEarlierTime.IsValid);
        Assert.True(sameMaxDayLaterTime.IsValid);
        Assert.False(outOfRange.IsValid);
    }

    [Fact]
    public void ValidateDateRange_AllCombinations_HandledCorrectly()
    {
        var d1 = new DateTimeOffset(2026, 3, 1, 0, 0, 0, TimeSpan.Zero);
        var d1Later = new DateTimeOffset(2026, 3, 1, 23, 0, 0, TimeSpan.Zero);
        var d2 = new DateTimeOffset(2026, 3, 15, 0, 0, 0, TimeSpan.Zero);

        Assert.True(InputValidator.ValidateDateRange(null, null).IsValid);
        Assert.True(InputValidator.ValidateDateRange(d1, null).IsValid);
        Assert.True(InputValidator.ValidateDateRange(null, d2).IsValid);
        Assert.True(InputValidator.ValidateDateRange(d1, d2).IsValid);
        Assert.True(InputValidator.ValidateDateRange(d1Later, d1).IsValid); // Same calendar day
        Assert.False(InputValidator.ValidateDateRange(d2, d1).IsValid);
    }
}