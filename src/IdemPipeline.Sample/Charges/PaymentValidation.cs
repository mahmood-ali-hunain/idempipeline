using System.Text.RegularExpressions;

namespace IdemPipeline.Sample.Charges;

/// <summary>Shared input validation for money-moving request bodies (charges, refunds).</summary>
public static partial class PaymentValidation
{
    public const decimal MaxAmount = 1_000_000m;

    [GeneratedRegex("^[A-Z]{3}$")]
    private static partial Regex CurrencyPattern();

    public static void ValidateAmountAndCurrency(decimal amount, string? currency, Dictionary<string, string[]> errors)
    {
        if (amount <= 0 || amount > MaxAmount)
        {
            errors["amount"] = [$"Amount must be greater than zero and at most {MaxAmount:0}."];
        }

        if (currency is null || !CurrencyPattern().IsMatch(currency))
        {
            errors["currency"] = ["Currency must be exactly 3 uppercase letters (ISO 4217)."];
        }
    }
}
