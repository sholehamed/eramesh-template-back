using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Modules.System.Identity.Infrastructure.Persistence.Contexts;

#nullable disable

namespace Modules.Identity.Migrations;

/// <summary>
/// Keep the effective 32-byte hash limit, but reject oversized binary writes
/// instead of allowing SQL Server to silently truncate them to 32 bytes.
/// These SQL-owned tables are intentionally absent from the EF model.
/// </summary>
[DbContext(typeof(IdentityDbContext))]
[Migration("20261227200000_initialcredentialhashbounds")]
public sealed class InitialCredentialHashBounds : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        // Allow one sentinel byte at the physical column boundary. Even if a
        // conversion truncates a larger input to 33 bytes, CHECK rejects it.
        // Existing valid values are unaffected. Recreate token indexes unchanged.
        migrationBuilder.Sql("""
            DROP INDEX [UX_TenantMemberInvitations_TokenHash] ON [dbo].[TenantMemberInvitations];
            ALTER TABLE [dbo].[TenantMemberInvitations]
                ALTER COLUMN [TokenHash] varbinary(33) NOT NULL;
            ALTER TABLE [dbo].[TenantMemberInvitations] WITH CHECK
                ADD CONSTRAINT [CK_TenantMemberInvitations_TokenHash_Length]
                CHECK (DATALENGTH([TokenHash]) <= 32);
            CREATE UNIQUE INDEX [UX_TenantMemberInvitations_TokenHash]
                ON [dbo].[TenantMemberInvitations] ([TokenHash]);
            """);
        migrationBuilder.Sql("""
            ALTER TABLE [dbo].[TenantMemberInvitations]
                ALTER COLUMN [RecipientEmailHash] varbinary(33) NOT NULL;
            ALTER TABLE [dbo].[TenantMemberInvitations] WITH CHECK
                ADD CONSTRAINT [CK_TenantMemberInvitations_RecipientEmailHash_Length]
                CHECK (DATALENGTH([RecipientEmailHash]) <= 32);
            """);
        migrationBuilder.Sql("""
            DROP INDEX [UX_TenantMemberFirstLoginChallenges_TokenHash] ON [dbo].[TenantMemberFirstLoginChallenges];
            ALTER TABLE [dbo].[TenantMemberFirstLoginChallenges]
                ALTER COLUMN [TokenHash] varbinary(33) NOT NULL;
            ALTER TABLE [dbo].[TenantMemberFirstLoginChallenges] WITH CHECK
                ADD CONSTRAINT [CK_TenantMemberFirstLoginChallenges_TokenHash_Length]
                CHECK (DATALENGTH([TokenHash]) <= 32);
            CREATE UNIQUE INDEX [UX_TenantMemberFirstLoginChallenges_TokenHash]
                ON [dbo].[TenantMemberFirstLoginChallenges] ([TokenHash]);
            """);
        migrationBuilder.Sql("""
            DROP INDEX [UX_SystemAccountFirstLoginChallenges_TokenHash] ON [dbo].[SystemAccountFirstLoginChallenges];
            ALTER TABLE [dbo].[SystemAccountFirstLoginChallenges]
                ALTER COLUMN [TokenHash] varbinary(33) NOT NULL;
            ALTER TABLE [dbo].[SystemAccountFirstLoginChallenges] WITH CHECK
                ADD CONSTRAINT [CK_SystemAccountFirstLoginChallenges_TokenHash_Length]
                CHECK (DATALENGTH([TokenHash]) <= 32);
            CREATE UNIQUE INDEX [UX_SystemAccountFirstLoginChallenges_TokenHash]
                ON [dbo].[SystemAccountFirstLoginChallenges] ([TokenHash]);
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        // All stored values satisfy the current CHECK. Downgrade restores the
        // legacy truncation behavior, so it requires an explicitly approved release rollback.
        migrationBuilder.Sql("""
            DROP INDEX [UX_SystemAccountFirstLoginChallenges_TokenHash] ON [dbo].[SystemAccountFirstLoginChallenges];
            ALTER TABLE [dbo].[SystemAccountFirstLoginChallenges]
                DROP CONSTRAINT [CK_SystemAccountFirstLoginChallenges_TokenHash_Length];
            ALTER TABLE [dbo].[SystemAccountFirstLoginChallenges]
                ALTER COLUMN [TokenHash] varbinary(32) NOT NULL;
            CREATE UNIQUE INDEX [UX_SystemAccountFirstLoginChallenges_TokenHash]
                ON [dbo].[SystemAccountFirstLoginChallenges] ([TokenHash]);
            """);
        migrationBuilder.Sql("""
            DROP INDEX [UX_TenantMemberFirstLoginChallenges_TokenHash] ON [dbo].[TenantMemberFirstLoginChallenges];
            ALTER TABLE [dbo].[TenantMemberFirstLoginChallenges]
                DROP CONSTRAINT [CK_TenantMemberFirstLoginChallenges_TokenHash_Length];
            ALTER TABLE [dbo].[TenantMemberFirstLoginChallenges]
                ALTER COLUMN [TokenHash] varbinary(32) NOT NULL;
            CREATE UNIQUE INDEX [UX_TenantMemberFirstLoginChallenges_TokenHash]
                ON [dbo].[TenantMemberFirstLoginChallenges] ([TokenHash]);
            """);
        migrationBuilder.Sql("""
            ALTER TABLE [dbo].[TenantMemberInvitations]
                DROP CONSTRAINT [CK_TenantMemberInvitations_RecipientEmailHash_Length];
            ALTER TABLE [dbo].[TenantMemberInvitations]
                ALTER COLUMN [RecipientEmailHash] varbinary(32) NOT NULL;
            """);
        migrationBuilder.Sql("""
            DROP INDEX [UX_TenantMemberInvitations_TokenHash] ON [dbo].[TenantMemberInvitations];
            ALTER TABLE [dbo].[TenantMemberInvitations]
                DROP CONSTRAINT [CK_TenantMemberInvitations_TokenHash_Length];
            ALTER TABLE [dbo].[TenantMemberInvitations]
                ALTER COLUMN [TokenHash] varbinary(32) NOT NULL;
            CREATE UNIQUE INDEX [UX_TenantMemberInvitations_TokenHash]
                ON [dbo].[TenantMemberInvitations] ([TokenHash]);
            """);
    }
}
