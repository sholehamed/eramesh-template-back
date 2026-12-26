namespace Domain.Shared.Common
{
    public interface IMustHaveTenant
    {
        public Guid TenantId { get; set; }
    }
}
