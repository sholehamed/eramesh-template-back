using Modules.System.Identity.Web.Endpoints;
using Xunit;

public sealed class PublicSignupOfferTests
{
    [Fact]
    public void Signup_requires_exact_published_irr_offer_even_for_legacy_codes()
    {
        PublicPlans.PublicPlanCard[] cards =
        [
            new("solo", Guid.NewGuid(), "Solo", null, null, false, 1,
                [new("monthly", "IRR", 100), new("yearly", "USD", 20)], []),
            new("new-plan", Guid.NewGuid(), "New plan", null, null, false, 2,
                [new("yearly", "IRR", 0)], []),
            new("fractional", Guid.NewGuid(), "Fractional", null, null, false, 3,
                [new("monthly", "IRR", 1.5m)], []),
            new("oversized", Guid.NewGuid(), "Oversized", null, null, false, 4,
                [new("monthly", "IRR", 1_000_000_000_001m)], []),
            new("valid", Guid.NewGuid(), "Valid", null, null, false, 5,
                [new("yearly", "IRR", 1_000_000_000_000m)], [])
        ];
        Assert.True(PublicSignup.IsAdvertisedOffer(cards, "solo", "monthly"));
        Assert.False(PublicSignup.IsAdvertisedOffer(cards, "new-plan", "yearly"));
        Assert.False(PublicSignup.IsAdvertisedOffer(cards, "fractional", "monthly"));
        Assert.False(PublicSignup.IsAdvertisedOffer(cards, "oversized", "monthly"));
        Assert.True(PublicSignup.IsAdvertisedOffer(cards, "valid", "yearly"));
        Assert.False(PublicSignup.IsAdvertisedOffer(cards, "solo", "yearly"));
        Assert.False(PublicSignup.IsAdvertisedOffer(cards, "salon-pro", "monthly"));
        Assert.False(PublicSignup.IsAdvertisedOffer(cards, "unselected", "monthly"));
        Assert.False(PublicSignup.IsAdvertisedOffer([], "solo", "monthly"));
    }
}
