using System.Data;
using System.Data.Common;
using Npgsql;
using NpgsqlTypes;

namespace Infrastructure.Shared.Persistence;

/// <summary>Bind explicit ADO.NET types without losing UTC timestamp precision across providers.</summary>
public static class ProviderDbCommand
{
    public static void AddParameter(DbCommand command, string name, DbType type, object value, int? size = null)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        if (parameter is NpgsqlParameter pg && type == DbType.DateTime2)
            pg.NpgsqlDbType = NpgsqlDbType.TimestampTz;
        else
            parameter.DbType = type;
        if (size.HasValue) parameter.Size = size.Value;
        parameter.Value = value;
        command.Parameters.Add(parameter);
    }
}
