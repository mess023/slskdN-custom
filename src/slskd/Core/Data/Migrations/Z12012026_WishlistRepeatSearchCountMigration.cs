// <copyright file="Z12012026_WishlistRepeatSearchCountMigration.cs" company="slskdN Team">
//     Copyright (c) slskdN Team. All rights reserved.
// </copyright>

namespace slskd.Migrations;

using System;
using Microsoft.Data.Sqlite;
using Serilog;

/// <summary>
///     Adds RepeatSearchCount to the wishlist database: how often a track item repeated its search after every
///     result it could download had failed.
/// </summary>
public sealed class Z12012026_WishlistRepeatSearchCountMigration
{
    public Z12012026_WishlistRepeatSearchCountMigration(string connectionString)
    {
        ConnectionString = connectionString;
    }

    private string ConnectionString { get; }
    private ILogger Log { get; } = Serilog.Log.ForContext<Z12012026_WishlistRepeatSearchCountMigration>();

    public void Apply()
    {
        try
        {
            using var connection = new SqliteConnection(ConnectionString);
            connection.Open();

            using (var table = new SqliteCommand("SELECT name FROM sqlite_master WHERE type='table' AND name='WishlistItems'", connection))
            {
                if (table.ExecuteScalar() == null)
                {
                    return;
                }
            }

            using (var columns = new SqliteCommand("SELECT COUNT(*) FROM pragma_table_info('WishlistItems') WHERE name = 'RepeatSearchCount'", connection))
            {
                if (Convert.ToInt64(columns.ExecuteScalar()) > 0)
                {
                    return;
                }
            }

            using var alter = new SqliteCommand("ALTER TABLE WishlistItems ADD COLUMN RepeatSearchCount INTEGER NOT NULL DEFAULT 0", connection);
            alter.ExecuteNonQuery();
            Log.Information("> Added RepeatSearchCount to WishlistItems.");
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Wishlist repeat-search-count migration failed: {Message}", ex.Message);
        }
    }
}
