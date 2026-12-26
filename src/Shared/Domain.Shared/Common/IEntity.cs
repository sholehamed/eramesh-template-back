namespace Domain.Shared.Common
{
    public interface IEntity
    {
        public Guid Id { get;  }
        public byte[] RowVersion { get;  }
    }
}
