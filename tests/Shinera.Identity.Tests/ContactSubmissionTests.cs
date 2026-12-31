using Server.Contact;
using Xunit;

namespace Shinera.Identity.Tests;

public class ContactSubmissionTests
{
    [Theory]
    [InlineData(null, null, false)]
    [InlineData(" ", "   ", false)]
    [InlineData("user@example.org", null, true)]
    [InlineData(null, "+۹۸ ۹۱۲-۳۴۵-۶۷۸۹", true)]
    [InlineData("bad", "۰۹۱۲۳۴۵۶۷۸۹", false)]
    [InlineData("user@example.org", "---", false)]
    [InlineData("user@example.org", "123", false)]
    [InlineData("user@example.org\n", null, false)]
    public void ChecksEverySuppliedChannel(string? email, string? phone, bool expected)
    {
        var input = new ContactSubmission("نمونه", email, phone, "پیام");
        Assert.Equal(expected, new ContactSubmissionValidator().Validate(input).IsValid);
    }

    [Fact]
    public void PreservesLocalPrefixAndBoundsMessage()
    {
        var input = new ContactSubmission("نمونه", null, "۰۹١٢ ۳۴۵-۶۷۸۹", new string('x', 2000));
        Assert.Equal("09123456789", input.Normalize().ContactPhone);
        var validator = new ContactSubmissionValidator();
        Assert.True(validator.Validate(input).IsValid);
        Assert.False(validator.Validate(input with { ContactMessage = new string('x', 2001) }).IsValid);
        Assert.False(validator.Validate(input with { ContactMessage = " " }).IsValid);
        Assert.False(validator.Validate(input with { ContactName = null }).IsValid);
    }
}
