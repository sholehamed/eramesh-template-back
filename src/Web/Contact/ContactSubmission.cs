using FluentValidation;
using System.Text.RegularExpressions;

namespace Server.Contact;

public sealed record ContactSubmission(string? ContactName, string? ContactEmail, string? ContactPhone, string? ContactMessage)
{
    public ContactSubmission Normalize() => new(
        ContactName?.Trim(), ContactEmail?.Trim(),
        NormalizePhone(ContactPhone), ContactMessage?.Trim());

    private static string NormalizePhone(string? phone) =>
        string.Concat((phone ?? "").Trim().Where(c => c is not (' ' or '-' or '(' or ')')).Select(c => c switch
        {
            >= '۰' and <= '۹' => (char)('0' + c - '۰'),
            >= '٠' and <= '٩' => (char)('0' + c - '٠'),
            _ => c
        }));
}

public sealed class ContactSubmissionValidator : AbstractValidator<ContactSubmission>
{
    public ContactSubmissionValidator()
    {
        RuleFor(x => x.ContactName).NotEmpty().MaximumLength(100)
            .Must(v => v is null || !v.Any(char.IsControl));
        RuleFor(x => x.ContactMessage).NotEmpty().MaximumLength(2000)
            .Must(v => v is null || !v.Contains('\0'));
        RuleFor(x => x.ContactEmail).MaximumLength(254).Must(v => v is null || !v.Any(char.IsControl));
        RuleFor(x => x.ContactPhone).MaximumLength(32).Must(v => v is null || !v.Any(char.IsControl));
        RuleFor(x => x).Custom((raw, context) =>
        {
            if (raw.ContactEmail?.Length > 254 || raw.ContactPhone?.Length > 32 ||
                raw.ContactName?.Length > 100 || raw.ContactMessage?.Length > 2000) return;

            var value = raw.Normalize();
            if (string.IsNullOrEmpty(value.ContactEmail) && string.IsNullOrEmpty(value.ContactPhone))
                context.AddFailure(nameof(raw.ContactEmail), "ایمیل یا شماره تماس را وارد کنید.");
            if (!string.IsNullOrEmpty(value.ContactEmail) &&
                !Regex.IsMatch(value.ContactEmail, @"\A[^\s@]+@[^\s@.]+(?:\.[^\s@.]+)+\z", RegexOptions.NonBacktracking))
                context.AddFailure(nameof(raw.ContactEmail), "ایمیل معتبر نیست.");
            if (!string.IsNullOrWhiteSpace(raw.ContactPhone) &&
                !Regex.IsMatch(value.ContactPhone!, @"\A\+?[0-9]{7,15}\z", RegexOptions.NonBacktracking))
                context.AddFailure(nameof(raw.ContactPhone), "شماره تماس معتبر نیست.");
        });
    }
}
