namespace Modules.System.Identity.Web.Util;

/// <summary>Rules for authoring and selling new catalog offers; historical orders are unchanged.</summary>
internal static class CatalogOfferRules
{
    internal static bool IsValidPrice(string billingCycle, string currency, decimal amount) =>
        billingCycle is ("monthly" or "yearly") && currency == "IRR" &&
        amount >= 1m && amount <= 1_000_000_000_000m && decimal.Truncate(amount) == amount;
}
