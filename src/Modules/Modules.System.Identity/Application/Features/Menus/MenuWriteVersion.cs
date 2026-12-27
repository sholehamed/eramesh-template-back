namespace Modules.System.Identity.Application.Features.Menus;

/// <summary>Opaque provider-generated version, never mapped back onto an entity.</summary>
public static class MenuWriteVersion
{
    public static void Check(byte[] current, string? expected)
    {
        if (expected is null) return; // older API clients
        Span<byte> decoded = stackalloc byte[8];
        if (expected.Length != 12 || !Convert.TryFromBase64String(expected, decoded, out var written) ||
            written != decoded.Length || Convert.ToBase64String(decoded) != expected)
            throw new FluentValidation.ValidationException("Invalid menu version.");
        if (current is null || !decoded.SequenceEqual(current))
            throw new MenuWriteConflictException();
    }
}

public sealed class MenuWriteConflictException() : Exception("The menu data changed. Reload before trying again.") { }
