using Domain.Shared.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using System.Buffers.Binary;

namespace Infrastructure.Shared.Persistence.Configurations;

/// <summary>Maps the existing opaque eight-byte token to PostgreSQL's database-managed xmin.</summary>
public static class PostgreSqlRowVersion
{
    public static void Configure<TEntity>(EntityTypeBuilder<TEntity> builder) where TEntity : class, IEntity
        => Configure(builder.Property(e => e.RowVersion));

    public static void Configure(PropertyBuilder<byte[]> property)
    {
        property.HasConversion(value => ToXmin(value), value => FromXmin(value))
            .HasColumnName("xmin")
            .HasColumnType("xid")
            .IsRowVersion();
    }

    private static uint ToXmin(byte[] value)
    {
        if (value.Length != sizeof(ulong))
            throw new InvalidOperationException("Invalid PostgreSQL concurrency token.");
        return checked((uint)BinaryPrimitives.ReadUInt64BigEndian(value));
    }

    private static byte[] FromXmin(uint value)
    {
        var bytes = new byte[sizeof(ulong)];
        BinaryPrimitives.WriteUInt64BigEndian(bytes, value);
        return bytes;
    }
}
