using System.Data.Common;
using System.Text.RegularExpressions;

namespace Bayubai.SharedKernel.Persistence;

// The API signs in as a login role that can only read and write rows, so a flaw in it cannot change or drop the schema.
public static partial class PostgresAccess
{
    private const string PasswordSetting = "bayubai.role_password";

    public static async Task EnsureLoginRoleAsync(DbConnection connection, string role, string password, CancellationToken cancellationToken)
    {
        CheckIdentifier(role);
        ArgumentException.ThrowIfNullOrEmpty(password);

        await using var lookup = connection.CreateCommand();
        lookup.CommandText = "SELECT count(*) FROM pg_roles WHERE rolname = @role";
        var parameter = lookup.CreateParameter();
        parameter.ParameterName = "role";
        parameter.Value = role;
        lookup.Parameters.Add(parameter);
        var exists = Convert.ToInt64(await lookup.ExecuteScalarAsync(cancellationToken)) > 0;

        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using var setting = connection.CreateCommand();
        setting.Transaction = transaction;
        setting.CommandText = $"SELECT set_config('{PasswordSetting}', @password, true)";
        var secret = setting.CreateParameter();
        secret.ParameterName = "password";
        secret.Value = password;
        setting.Parameters.Add(secret);
        await setting.ExecuteNonQueryAsync(cancellationToken);

        // Role statements take no bind parameters and command text is exported in traces, so the server builds the statement; an error is raised anew because PostgreSQL quotes the failed statement in its context.
        // ALTER keeps the password in step with the secret after a rotation.
        var verb = exists ? "ALTER" : "CREATE";
        await ExecuteAsync(connection, $"""
            DO $$ BEGIN
                EXECUTE format('{verb} ROLE {role} WITH LOGIN PASSWORD %L', current_setting('{PasswordSetting}'));
            EXCEPTION WHEN OTHERS THEN
                RAISE EXCEPTION USING ERRCODE = SQLSTATE, MESSAGE = 'could not set up the role {role}';
            END $$
            """, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public static Task GrantDataAccessAsync(DbConnection connection, string schema, string role, CancellationToken cancellationToken)
    {
        CheckIdentifier(schema);
        CheckIdentifier(role);
        return ExecuteAsync(connection, $"""
            GRANT USAGE ON SCHEMA {schema} TO {role};
            GRANT SELECT, INSERT, UPDATE, DELETE ON ALL TABLES IN SCHEMA {schema} TO {role};
            GRANT USAGE, SELECT ON ALL SEQUENCES IN SCHEMA {schema} TO {role};
            """, cancellationToken);
    }

    private static async Task ExecuteAsync(DbConnection connection, string sql, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static void CheckIdentifier(string name)
    {
        if (!Identifier().IsMatch(name))
        {
            throw new ArgumentException($"'{name}' is not a plain lower-case PostgreSQL identifier.", nameof(name));
        }
    }

    [GeneratedRegex("^[a-z_][a-z0-9_]{0,62}$")]
    private static partial Regex Identifier();
}
