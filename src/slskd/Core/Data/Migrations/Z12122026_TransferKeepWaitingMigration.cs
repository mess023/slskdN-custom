// <copyright file="Z12122026_TransferKeepWaitingMigration.cs" company="slskdN Team">
//     Copyright (c) slskdN Team. All rights reserved.
// </copyright>

namespace slskd.Migrations;

using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Data.Sqlite;
using Serilog;

/// <summary>
///     Adds KeepWaiting to transfer records: downloads that are not cancelled after the queue timeout.
/// </summary>
public class Z12122026_TransferKeepWaitingMigration : IMigration
{
    public Z12122026_TransferKeepWaitingMigration(ConnectionStringDictionary connectionStrings)
    {
        ConnectionString = connectionStrings[Database.Transfers];
    }

    private string ConnectionString { get; }
    private ILogger Log { get; } = Serilog.Log.ForContext<Z12122026_TransferKeepWaitingMigration>();

    public bool NeedsToBeApplied()
    {
        var schema = SchemaInspector.GetDatabaseSchema(ConnectionString);
        return schema.TryGetValue("Transfers", out var transfers) &&
            !HasColumn(transfers, "KeepWaiting");
    }

    public void Apply()
    {
        if (!NeedsToBeApplied())
        {
            Log.Information("> Migration {Name} is not necessary or has already been applied", nameof(Z12122026_TransferKeepWaitingMigration));
            return;
        }

        using var connection = new SqliteConnection(ConnectionString);
        connection.Open();
        using var transaction = connection.BeginTransaction();

        try
        {
            using var command = new SqliteCommand(
                "ALTER TABLE Transfers ADD COLUMN KeepWaiting INTEGER NOT NULL DEFAULT 0",
                connection,
                transaction);
            command.ExecuteNonQuery();

            transaction.Commit();
            Log.Information("> Added KeepWaiting to Transfers");
        }
        catch (Exception)
        {
            transaction.Rollback();
            throw;
        }
    }

    private static bool HasColumn(IEnumerable<SchemaInspector.ColumnInfo> columns, string name)
        => columns.Any(column => column.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
}
