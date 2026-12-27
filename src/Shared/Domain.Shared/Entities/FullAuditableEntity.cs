using Domain.Shared.Common;

namespace Domain.Shared.Entities
{
    public interface IFullAuditableEntity:IAuditableEntity, ISoftDelete
    {
       
    }
    public abstract class FullAuditableEntity : AuditableEntity, IAuditable, ISoftDelete, IFullAuditableEntity
    {
        public bool IsDeleted { get;private set; }
        public Guid? DeletedBy { get; private set; }
        public DateTime? DeletedAt { get; private set; }
        public string? DeletedByIp { get; private set; }
        protected FullAuditableEntity()
        {

        }
        protected FullAuditableEntity(ushort code) : base(code) { }
        protected FullAuditableEntity(ulong id, ushort code) : base(id, code) { }
        protected FullAuditableEntity(Guid id) : base(id) { }

        public void Delete(Guid userId, string ip)
        {
            IsDeleted = true;
            DeletedAt = DateTime.UtcNow;
            DeletedBy = userId;
            DeletedByIp = ip;
        }
    }
}
