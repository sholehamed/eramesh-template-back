using System.Data.Common;
using Infrastructure.Shared.Observability;
using Infrastructure.Shared.Persistence;

namespace EraMesh.Deployment;

/// <summary>Platform inbox, separate from tenant data. Called under the deployment lock.</summary>
public static class ContactInboxSchema
{
    public static async Task ApplyAsync(DbConnection connection, DatabaseProvider provider, CancellationToken ct)
    {
        await using var tx = await connection.BeginTransactionAsync(ct);
        await using var command = connection.CreateCommand();
        command.Transaction = tx;
        command.CommandText = provider switch
        {
            DatabaseProvider.PostgreSql => PostgreSqlV1,
            DatabaseProvider.SqlServer => SqlServerV1,
            _ => throw new NotSupportedException()
        };
        await SourceOwnedSqlTrace.ExecuteNonQueryAsync(command, ct);
        command.CommandText = provider == DatabaseProvider.PostgreSql
            ? """
              SELECT EXISTS (SELECT 1 FROM pg_indexes WHERE schemaname='public'
                AND tablename='foundation_contact_messages' AND indexname='ix_contact_inbox_v1')
              AND (SELECT count(*) FROM information_schema.columns
                WHERE table_schema='public' AND table_name='foundation_contact_messages'
                AND (column_name, data_type, coalesce(character_maximum_length,0), is_nullable) IN (
                  ('id','uuid',0,'NO'), ('received_utc','timestamp with time zone',0,'NO'),
                  ('sender_name','character varying',100,'NO'), ('email','character varying',254,'YES'),
                  ('phone','character varying',16,'YES'), ('message_body','character varying',2000,'NO')
                )) = 6
              """
            : """
              SELECT CASE WHEN EXISTS (SELECT 1 FROM sys.indexes
                WHERE object_id=OBJECT_ID('dbo.foundation_contact_messages')
                AND name='ix_contact_inbox_v1' AND is_disabled=0)
              AND (SELECT COUNT(*) FROM sys.columns c
                JOIN (VALUES ('id','uniqueidentifier',16,0), ('received_utc','datetime2',8,0),
                  ('sender_name','nvarchar',200,0), ('email','nvarchar',508,1),
                  ('phone','nvarchar',32,1), ('message_body','nvarchar',4000,0))
                  AS v(col,kind,bytes,nullable_flag)
                ON c.name=v.col AND TYPE_NAME(c.user_type_id)=v.kind AND c.max_length=v.bytes AND c.is_nullable=v.nullable_flag
                WHERE c.object_id=OBJECT_ID('dbo.foundation_contact_messages'))=6
              THEN 1 ELSE 0 END
              """;
        if (Convert.ToInt32(await SourceOwnedSqlTrace.ExecuteScalarAsync(command, ct)) != 1)
            throw new InvalidOperationException("Contact inbox schema verification failed.");
        await tx.CommitAsync(ct);
    }

    private const string PostgreSqlV1 = """
        CREATE TABLE IF NOT EXISTS public.foundation_contact_messages (
            id uuid PRIMARY KEY,
            received_utc timestamptz NOT NULL DEFAULT CURRENT_TIMESTAMP,
            sender_name varchar(100) NOT NULL,
            email varchar(254),
            phone varchar(16),
            message_body varchar(2000) NOT NULL,
            CONSTRAINT ck_contact_channel CHECK (email IS NOT NULL OR phone IS NOT NULL)
        );
        CREATE INDEX IF NOT EXISTS ix_contact_inbox_v1 ON public.foundation_contact_messages(received_utc DESC, id DESC);
        """;

    private const string SqlServerV1 = """
        IF OBJECT_ID(N'dbo.foundation_contact_messages', N'U') IS NULL
        BEGIN
            CREATE TABLE dbo.foundation_contact_messages (
                id uniqueidentifier NOT NULL PRIMARY KEY,
                received_utc datetime2(7) NOT NULL DEFAULT SYSUTCDATETIME(),
                sender_name nvarchar(100) NOT NULL,
                email nvarchar(254) NULL,
                phone nvarchar(16) NULL,
                message_body nvarchar(2000) NOT NULL,
                CONSTRAINT ck_contact_channel CHECK (email IS NOT NULL OR phone IS NOT NULL)
            );
            CREATE INDEX ix_contact_inbox_v1 ON dbo.foundation_contact_messages(received_utc DESC, id DESC);
        END
        """;
}
