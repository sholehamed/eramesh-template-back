using Domain.Shared.Common;

namespace Domain.Shared.Entities
{
    

    public abstract class AuditableEntity : Entity,  IAuditableEntity
    {
        public Guid CreatedBy { get; set; }
        public DateTime CreatedAt { get;  set; }
        public string? CreatedByIp { get; private set; }
        public Guid? LastModifiedBy { get;  set; }
        public DateTime? LastModifiedAt { get;  set; }
        public string? LastModifiedByIp { get; private set; }
        protected AuditableEntity() : base(Guid.CreateVersion7())
        {

        }
        protected AuditableEntity(ushort tableCode) : base(tableCode)
        {

        }
        protected AuditableEntity(ulong id, ushort tableCode) : base(id, tableCode)
        {

        }
        protected AuditableEntity(Guid id) : base(id)
        {

        }
        public void Create(Guid userId, string ip)
        {
            CreatedBy = userId;
            CreatedByIp = ip;
            CreatedAt = DateTime.UtcNow;
        }

        public void Modify(Guid userId, string ip)
        {
            LastModifiedBy = userId;
            LastModifiedByIp = ip;
            LastModifiedAt = DateTime.UtcNow;
        }
    }
}
