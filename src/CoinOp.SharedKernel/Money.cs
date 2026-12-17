using System.Globalization;

namespace CoinOp.SharedKernel;

/// <summary>An amount in one currency. Never use double for money.</summary>
public readonly record struct Money(decimal Amount, string Currency)
{
    public static Money Usd(decimal amount) => new(amount, "USD");
    public static Money Zero(string currency = "USD") => new(0m, currency);

    public static Money operator +(Money a, Money b) => new(a.Amount + b.Amount, SameCurrency(a, b));
    public static Money operator -(Money a, Money b) => new(a.Amount - b.Amount, SameCurrency(a, b));
    public static Money operator -(Money a) => a with { Amount = -a.Amount };

    public bool IsNegative => Amount < 0;

    public override string ToString() =>
        Currency == "USD"
            ? Amount.ToString("C", CultureInfo.GetCultureInfo("en-US"))
            : $"{Amount.ToString("0.00", CultureInfo.InvariantCulture)} {Currency}";

    private static string SameCurrency(Money a, Money b) =>
        a.Currency == b.Currency
            ? a.Currency
            : throw new InvalidOperationException($"Cannot combine {a.Currency} and {b.Currency}.");
}
