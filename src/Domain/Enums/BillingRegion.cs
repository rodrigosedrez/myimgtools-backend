namespace Domain.Enums;

public enum BillingRegion
{
    US = 0,
    BR = 1,
    LATAM = 2
}

public static class BillingRegionExtensions
{
    public static string ToLocale(this BillingRegion region) => region switch
    {
        BillingRegion.BR => "pt-BR",
        BillingRegion.LATAM => "es-419",
        _ => "en-US"
    };

    public static string ToCurrency(this BillingRegion region) => region switch
    {
        BillingRegion.BR => "BRL",
        _ => "USD"
    };

    public static BillingRegion ParseOrDefault(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return BillingRegion.US;

        return value.Trim().ToUpperInvariant() switch
        {
            "BR" or "PT-BR" or "BRL" or "BRAZIL" or "BRASIL" => BillingRegion.BR,
            "LATAM" or "ES" or "ES-419" or "MX" or "CO" or "CL" or "AR" or "PE" => BillingRegion.LATAM,
            _ => BillingRegion.US
        };
    }
}
