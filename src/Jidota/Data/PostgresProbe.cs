using Npgsql;

namespace Jidota.Data;

/// <summary>Whether a PostgreSQL server accepts a connection; the wait of ticket 12 asks it until it does.</summary>
internal interface IDatabaseProbe
{
    /// <summary>
    /// <c>true</c> when a connection opens and answers <c>SELECT 1</c>; <c>false</c> while the server is
    /// not there yet. A refused password is not "not yet": it throws <see cref="DatabaseAccessException"/>.
    /// </summary>
    Task<bool> AcceptsConnectionAsync(PostgresConnection postgres, string password, CancellationToken cancellationToken = default);
}

internal sealed class PostgresProbe : IDatabaseProbe
{
    // SQLSTATE 28P01 invalid_password, 28000 invalid_authorization_specification.
    private static readonly HashSet<string> Refused = ["28P01", "28000"];

    public async Task<bool> AcceptsConnectionAsync(PostgresConnection postgres, string password, CancellationToken cancellationToken = default)
    {
        // Unpooled: a connection broken while the server starts must not be handed out again.
        var builder = new NpgsqlConnectionStringBuilder(JidotaDatabase.ConnectionString(postgres, password))
        {
            Pooling = false,
            Timeout = 5,
        };
        try
        {
            await using var connection = new NpgsqlConnection(builder.ConnectionString);
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            await using var command = new NpgsqlCommand("SELECT 1", connection);
            await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (PostgresException e) when (Refused.Contains(e.SqlState))
        {
            // Npgsql's message names the user, never the password (Invariant 11).
            throw new DatabaseAccessException(
                $"PostgreSQL on {postgres.Host}:{postgres.Port} refused the password of secrets.json for user {postgres.User}.", e);
        }
        catch (Exception e) when (e is NpgsqlException or IOException or TimeoutException)
        {
            // Not listening yet, or the image's first start still initialising the database.
            return false;
        }
    }
}

/// <summary>The server answers but refuses the stored credentials: waiting does not help.</summary>
internal sealed class DatabaseAccessException(string message, Exception? inner = null) : Exception(message, inner);
