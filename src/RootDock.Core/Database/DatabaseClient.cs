using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace RootDock.Core.Database;

/// <summary>Onde e como conectar. O host já é o endereço final (ou a ponta local de um túnel SSH); no SQLite é o caminho do arquivo.</summary>
public sealed record DbEndpoint(string Host, int Port, string User, string Password, string? Database)
{
    public DbEngine Engine { get; init; } = DbEngine.MySql;
}

public sealed record DbColumn(string Name, string Type);

/// <summary>Resultado de um comando: linhas (texto pronto para mostrar; null = NULL) ou quantas linhas ele afetou.</summary>
public sealed record DbResult(IReadOnlyList<DbColumn> Columns, IReadOnlyList<string?[]> Rows, bool Truncated, long Affected, TimeSpan Elapsed)
{
    /// <summary>De que tabela as colunas vieram, quando todas vêm de uma só (é o que permite editar células); senão null.</summary>
    public DbSource? Source { get; init; }

    public bool HasRows => Columns.Count > 0;
}

/// <summary>
/// A tabela de origem de um resultado: o nome real de cada coluna nela (null = expressão, não editável)
/// e quais colunas do resultado fazem parte da chave primária. "Database" é o espaço (banco ou schema).
/// </summary>
public sealed record DbSource(string Database, string Table, IReadOnlyList<string?> BaseColumns, IReadOnlyList<int> KeyColumns);

public sealed record DbTable(string Name, bool IsView, long? Rows, long? Bytes, string Comment);

public sealed record DbColumnInfo(string Name, string Type, bool Nullable, string Key, string? Default, string Extra, string Comment);

public sealed record DbIndex(string Name, bool Unique, string Columns);

/// <summary>
/// Uma conexão com um banco (MySQL/MariaDB, PostgreSQL, SQL Server ou SQLite). Um comando por vez (a conexão é
/// uma conversa só). O que muda de um banco para o outro fica no <see cref="DbDialect"/>. O modo somente leitura
/// é imposto pelo servidor onde ele sabe fazer isso; onde não sabe, cada consulta roda numa transação que é desfeita.
/// Erros do servidor saem como <see cref="DbException"/>; <see cref="DbDialect.Describe"/> os põe em palavras.
/// </summary>
public sealed class DatabaseClient : IAsyncDisposable
{
    private readonly DbConnection _connection;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly bool _readOnly;
    private DbCommand? _running;
    private bool _manual; // transação manual pedida pela pessoa (bancos sem autocommit próprio)
    private bool _open; // há uma transação aberta por este cliente (idem)
    private bool _nativeManual; // o que o servidor diz (MySQL)

    public DatabaseClient(DbEndpoint endpoint, bool readOnly = false)
    {
        _readOnly = readOnly;
        Dialect = DbDialect.For(endpoint.Engine);
        _connection = Dialect.Create(endpoint, readOnly);
    }

    public DbDialect Dialect { get; }

    public DbEngine Engine => Dialect.Engine;

    /// <summary>Versão do servidor, como ele informa ("8.0.36", "10.11.6-MariaDB", "16.3").</summary>
    public string ServerVersion { get; private set; } = "";

    /// <summary>Produto e versão para mostrar ("MariaDB 11.4.4", "PostgreSQL 16.3").</summary>
    public string Product => Dialect.VersionLabel(ServerVersion);

    public bool IsMariaDb => ServerVersion.Contains("MariaDB", StringComparison.OrdinalIgnoreCase);

    /// <summary>Espaço selecionado (banco no MySQL e no SQL Server, schema no PostgreSQL), ou null.</summary>
    public string? CurrentDatabase { get; private set; }

    /// <summary>Transação manual: nada é gravado de vez até o COMMIT.</summary>
    public bool ManualCommit => Dialect.NativeAutocommit ? _nativeManual : _manual || _open;

    /// <summary>Comandos de escrita rodados desde o último COMMIT/ROLLBACK, em transação manual.</summary>
    public int Pending { get; private set; }

    public bool IsOpen => _connection.State == ConnectionState.Open;

    public async Task OpenAsync(CancellationToken ct)
    {
        await _connection.OpenAsync(ct).ConfigureAwait(false);
        ServerVersion = _connection.ServerVersion;
        if (_readOnly)
        {
            var setup = Dialect.ReadOnlySetup;
            for (var i = 0; i < setup.Count; i++)
            {
                try
                {
                    await ScalarAsync(setup[i], ct).ConfigureAwait(false);
                }
                catch (DbException) when (i > 0)
                {
                    // limite de tempo que esta versão do servidor não tem: segue sem ele
                }
            }
        }

        CurrentDatabase = await ScalarAsync(Dialect.CurrentSpaceSql, ct).ConfigureAwait(false) as string;
    }

    /// <summary>Roda um comando. Erros do servidor saem como <see cref="DbException"/>.</summary>
    public async Task<DbResult> RunAsync(string sql, int maxRows, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        DbTransaction? discard = null;
        try
        {
            var statement = SqlScript.Split(sql, Engine).FirstOrDefault();
            var kind = statement is null ? SqlKind.Other : SqlScript.Kind(statement);
            if (!Dialect.NativeAutocommit && _manual && !_open && !_readOnly && kind is SqlKind.Write or SqlKind.Schema or SqlKind.Other)
            {
                // Transação manual num banco sem autocommit próprio: quem abre é o cliente, na primeira escrita.
                await ScalarAsync(Dialect.Begin, ct).ConfigureAwait(false);
                _open = true;
            }

            if (_readOnly && Dialect.RollbackReads)
            {
                discard = await _connection.BeginTransactionAsync(ct).ConfigureAwait(false);
            }

            var watch = Stopwatch.StartNew();
            await using var command = _connection.CreateCommand();
            command.CommandText = sql;
            command.Transaction = discard;
            _running = command;
            var columns = new List<DbColumn>();
            var rows = new List<string?[]>();
            var truncated = false;
            DbSource? source = null;
            long affected;
            var reader = await command.ExecuteReaderAsync(Dialect.Behavior(statement), ct).ConfigureAwait(false);
            try
            {
                var fields = reader.VisibleFieldCount; // com KeyInfo o SQL Server acrescenta colunas escondidas (as da chave)
                if (fields > 0)
                {
                    for (var i = 0; i < fields; i++)
                    {
                        columns.Add(new DbColumn(reader.GetName(i), reader.GetDataTypeName(i)));
                    }

                    source = await SourceAsync(reader, fields, ct).ConfigureAwait(false);
                    while (await reader.ReadAsync(ct).ConfigureAwait(false))
                    {
                        if (rows.Count >= maxRows)
                        {
                            truncated = true;
                            command.Cancel(); // não vale a pena receber o resto só para jogar fora
                            break;
                        }

                        var row = new string?[fields];
                        for (var i = 0; i < row.Length; i++)
                        {
                            row[i] = Format(reader.GetValue(i));
                        }

                        rows.Add(row);
                    }
                }

                if (!truncated)
                {
                    while (await reader.NextResultAsync(ct).ConfigureAwait(false))
                    {
                        // procedures devolvem vários resultados: fica o primeiro, o resto é consumido
                    }
                }

                affected = Math.Max(reader.RecordsAffected, 0);
            }
            finally
            {
                try
                {
                    await reader.DisposeAsync().ConfigureAwait(false);
                }
                catch (DbException) when (truncated)
                {
                    // o servidor avisa que a consulta foi interrompida: fomos nós, ao cortar no limite
                }
            }

            watch.Stop();
            if (statement is not null)
            {
                await AfterAsync(statement, kind, CancellationToken.None).ConfigureAwait(false);
            }

            return new DbResult(columns, rows, truncated, affected, watch.Elapsed) { Source = source };
        }
        catch (DbException ex) when (ct.IsCancellationRequested && Dialect.Cancelled(ex))
        {
            throw new OperationCanceledException(ct);
        }
        finally
        {
            _running = null;
            if (discard is not null)
            {
                try
                {
                    await discard.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                    await discard.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is DbException or InvalidOperationException or IOException)
                {
                    // a conexão caiu: o servidor desfaz sozinho
                }
            }

            _gate.Release();
        }
    }

    /// <summary>Roda um comando com valores à parte (@p0, @p1...): nada do que a pessoa digitou entra no texto do SQL.</summary>
    public async Task<long> ExecuteAsync(string sql, IReadOnlyList<string?> values, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var command = _connection.CreateCommand();
            command.CommandText = sql;
            Dialect.Bind(command, values);
            _running = command;
            return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _running = null;
            _gate.Release();
        }
    }

    /// <summary>
    /// Garante que há uma transação aberta quando a aba está em modo manual (antes de um SAVEPOINT, que nos
    /// bancos sem autocommit próprio só existe dentro de uma transação).
    /// </summary>
    public async Task EnsureTransactionAsync(CancellationToken ct)
    {
        if (!Dialect.NativeAutocommit && _manual && !_open)
        {
            await ExecuteAsync(Dialect.Begin, [], ct).ConfigureAwait(false);
            _open = true;
        }
    }

    /// <summary>Alterações feitas fora de <see cref="RunAsync"/> (edição de células) entram na conta das pendências.</summary>
    public void AddPending(int count)
    {
        if (ManualCommit)
        {
            Pending += count;
        }
    }

    /// <summary>Interrompe o comando em andamento (o servidor recebe o pedido de cancelamento).</summary>
    public void Cancel()
    {
        try
        {
            _running?.Cancel();
        }
        catch (Exception ex) when (ex is DbException or InvalidOperationException or ObjectDisposedException)
        {
            // o comando terminou no meio do caminho
        }
    }

    public async Task SetManualCommitAsync(bool manual, CancellationToken ct)
    {
        if (Dialect.NativeAutocommit)
        {
            await RunAsync(manual ? "SET autocommit = 0" : "SET autocommit = 1", 1, ct).ConfigureAwait(false);
            return;
        }

        if (!manual && _open)
        {
            await CommitAsync(ct).ConfigureAwait(false); // voltar para Auto grava o que estava pendente, como no MySQL
        }

        _manual = manual;
    }

    public async Task CommitAsync(CancellationToken ct)
    {
        if (Dialect.NativeAutocommit || _open)
        {
            await RunAsync("COMMIT", 1, ct).ConfigureAwait(false);
        }
    }

    public async Task RollbackAsync(CancellationToken ct)
    {
        if (Dialect.NativeAutocommit || _open)
        {
            await RunAsync("ROLLBACK", 1, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Os espaços que este usuário enxerga (bancos no MySQL e no SQL Server; schemas no PostgreSQL).</summary>
    public async Task<IReadOnlyList<string>> DatabasesAsync(CancellationToken ct) =>
        (await RunAsync(Dialect.SpacesSql, 10_000, ct).ConfigureAwait(false)).Rows.Select(r => r[0] ?? "").ToList();

    public async Task<IReadOnlyList<DbTable>> TablesAsync(string database, CancellationToken ct)
    {
        var result = await RunAsync(Dialect.TablesSql(database), 100_000, ct).ConfigureAwait(false);
        return result.Rows.Select(r => new DbTable(r[0] ?? "", r[1] == "1", Number(r[2]), Number(r[3]), r[4] ?? "")).ToList();
    }

    public async Task<IReadOnlyList<DbColumnInfo>> ColumnsAsync(string database, string table, CancellationToken ct)
    {
        var result = await RunAsync(Dialect.ColumnsSql(database, table), 10_000, ct).ConfigureAwait(false);
        return result.Rows.Select(r => new DbColumnInfo(r[0] ?? "", r[1] ?? "", r[2] == "YES", r[3] ?? "", r[4], r[5] ?? "", r[6] ?? "")).ToList();
    }

    public async Task<IReadOnlyList<DbIndex>> IndexesAsync(string database, string table, CancellationToken ct)
    {
        var result = await RunAsync(Dialect.IndexesSql(database, table), 10_000, ct).ConfigureAwait(false);
        return result.Rows.Select(r => new DbIndex(r[0] ?? "", r[1] == "0", r[2] ?? "")).ToList();
    }

    /// <summary>
    /// O comando que recria a tabela ou a view. Onde o banco não devolve isso pronto, é montado a partir das
    /// colunas e dos índices (e vem marcado como reconstruído).
    /// </summary>
    public async Task<string> DefinitionAsync(string database, string table, bool view, CancellationToken ct)
    {
        if (Dialect.DefinitionSql(database, table, view) is { } ready)
        {
            var result = await RunAsync(ready.Sql, 1, ct).ConfigureAwait(false);
            return result.Rows.Count > 0 && result.Rows[0].Length > ready.Column ? result.Rows[0][ready.Column] ?? "" : "";
        }

        var columns = await ColumnsAsync(database, table, ct).ConfigureAwait(false);
        var indexes = await IndexesAsync(database, table, ct).ConfigureAwait(false);
        var text = new StringBuilder($"-- Reconstruído pelo RootDock a partir do catálogo ({Dialect.Name} não tem um comando que devolva isto pronto).\n");
        text.Append("CREATE TABLE ").Append(Dialect.Table(database, table)).Append(" (\n");
        var lines = columns.Select(c =>
            $"    {Dialect.Quote(c.Name)} {c.Type}{(c.Nullable ? "" : " NOT NULL")}{(c.Default is { Length: > 0 } value ? " DEFAULT " + value : "")}{(c.Extra.Length > 0 ? " /* " + c.Extra + " */" : "")}").ToList();
        var primary = columns.Where(c => c.Key == "PRI").Select(c => Dialect.Quote(c.Name)).ToList();
        if (primary.Count > 0)
        {
            lines.Add($"    PRIMARY KEY ({string.Join(", ", primary)})");
        }

        text.AppendJoin(",\n", lines).Append("\n);\n");
        foreach (var index in indexes)
        {
            text.Append($"-- {(index.Unique ? "índice único" : "índice")} {index.Name}: {index.Columns}\n");
        }

        return text.ToString();
    }

    /// <summary>O valor de uma célula como texto (null = NULL).</summary>
    public static string? Format(object? value) => value switch
    {
        null or DBNull => null,
        string text => text,
        bool flag => flag ? "1" : "0",
        DateTime date => date.ToString(date.TimeOfDay == TimeSpan.Zero ? "yyyy-MM-dd" : date.Millisecond == 0 && date.Microsecond == 0 ? "yyyy-MM-dd HH:mm:ss" : "yyyy-MM-dd HH:mm:ss.ffffff", CultureInfo.InvariantCulture),
        DateTimeOffset date => date.ToString("yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture),
        DateOnly date => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        TimeOnly time => time.ToString(time.Millisecond == 0 ? "HH:mm:ss" : "HH:mm:ss.ffffff", CultureInfo.InvariantCulture),
        TimeSpan time => (time < TimeSpan.Zero ? "-" : "") + $"{(int)Math.Abs(time.TotalHours):00}:{Math.Abs(time.Minutes):00}:{Math.Abs(time.Seconds):00}",
        byte[] bytes => bytes.Length == 0 ? "" : "0x" + Convert.ToHexString(bytes, 0, Math.Min(bytes.Length, 64)) + (bytes.Length > 64 ? $"… ({bytes.Length} bytes)" : ""),
        Array items => "{" + string.Join(",", items.Cast<object?>().Select(item => Format(item) ?? "NULL")) + "}", // vetores do PostgreSQL
        IFormattable number => number.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString(),
    };

    public async ValueTask DisposeAsync()
    {
        Cancel();
        try
        {
            await _connection.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is DbException or IOException or ObjectDisposedException or InvalidOperationException)
        {
            // a rede já tinha caído
        }

        _gate.Dispose();
    }

    /// <summary>De que tabela vieram as colunas, se todas vêm de uma só e a chave primária está entre elas.</summary>
    private async Task<DbSource?> SourceAsync(DbDataReader reader, int fields, CancellationToken ct)
    {
        IReadOnlyList<System.Data.Common.DbColumn> schema;
        try
        {
            schema = await reader.GetColumnSchemaAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is NotSupportedException or InvalidOperationException or DbException)
        {
            return null; // o driver não soube dizer: o resultado fica só para leitura
        }

        (string Space, string Table)? origin = null;
        var names = new string?[fields];
        var keys = new List<int>();
        for (var i = 0; i < Math.Min(fields, schema.Count); i++)
        {
            var column = schema[i];
            if (string.IsNullOrEmpty(column.BaseColumnName) || Dialect.Source(column, CurrentDatabase) is not { } from)
            {
                continue; // expressão (COUNT, CONCAT...): não vem de coluna nenhuma
            }

            if (origin is not null && origin != from)
            {
                return null; // JOIN: mais de uma tabela
            }

            origin = from;
            names[i] = column.BaseColumnName;
            if (column.IsKey == true)
            {
                keys.Add(i);
            }
        }

        return origin is null || keys.Count == 0 ? null : new DbSource(origin.Value.Space, origin.Value.Table, names, keys);
    }

    private async Task AfterAsync(SqlStatement statement, SqlKind kind, CancellationToken ct)
    {
        if (Dialect.ChangesSpace(statement))
        {
            CurrentDatabase = await ScalarAsync(Dialect.CurrentSpaceSql, ct).ConfigureAwait(false) as string;
            if (Dialect.NativeAutocommit || kind != SqlKind.Transaction)
            {
                return;
            }
        }

        if (Dialect.NativeAutocommit)
        {
            if (kind == SqlKind.Session || kind == SqlKind.Transaction || kind == SqlKind.Schema)
            {
                // SET autocommit, START TRANSACTION, COMMIT, ROLLBACK e os comandos de estrutura (que gravam tudo
                // por conta própria) mudam o estado; o servidor é quem sabe o resultado.
                _nativeManual = Convert.ToInt64(await ScalarAsync("SELECT @@autocommit", ct).ConfigureAwait(false) ?? 1L, CultureInfo.InvariantCulture) == 0
                                || (statement.First is "START" or "BEGIN");
                if (statement.First is not ("SAVEPOINT" or "RELEASE") && !(statement.First == "ROLLBACK" && statement.Words.Contains("TO")) && !(statement.First is "START" or "BEGIN" && Pending == 0))
                {
                    Pending = 0;
                }
            }
            else if (kind is SqlKind.Write or SqlKind.Other && ManualCommit)
            {
                Pending++;
            }

            return;
        }

        if (kind == SqlKind.Transaction)
        {
            var partial = statement.Words.Contains("TO") || (statement.First == "ROLLBACK" && statement.Words.Count > 2); // ROLLBACK TO x / ROLLBACK TRANSACTION x
            // No T-SQL, BEGIN sozinho abre um bloco (BEGIN ... END), não uma transação.
            var begins = statement.First == "START"
                         || (statement.First == "BEGIN" && (Engine != DbEngine.SqlServer || (statement.Words.Count > 1 && statement.Words[1] is "TRAN" or "TRANSACTION")));
            if (begins)
            {
                _open = true;
            }
            else if (statement.First is "COMMIT" or "END" or "ABORT" || (statement.First == "ROLLBACK" && !partial))
            {
                _open = false;
                Pending = 0;
            }
        }
        else if (kind is SqlKind.Write or SqlKind.Schema or SqlKind.Other && _open)
        {
            Pending++;
        }
    }

    private async Task<object?> ScalarAsync(string sql, CancellationToken ct)
    {
        await using var command = _connection.CreateCommand();
        command.CommandText = sql;
        var value = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return value is DBNull ? null : value;
    }

    private static long? Number(string? text) =>
        decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out var value) && value >= 0 ? (long)value : null;
}
