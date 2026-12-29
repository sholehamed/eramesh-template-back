namespace Modules.System.Identity.Application.Abstractions;

/// <summary>Trusted host admission, held across body read, preparation and binding.</summary>
public interface IUserAvatarUploadAdmission
{
    int MaxInputBytes { get; }
    AvatarUploadAdmission TryAcquire();
}

public enum AvatarUploadAdmissionStatus { Granted, Denied, Limited }

public sealed record AvatarUploadAdmission(AvatarUploadAdmissionStatus Status, IDisposable? Lease = null)
    : IDisposable
{
    public void Dispose() => Lease?.Dispose();
}
