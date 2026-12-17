using RootDock.Core.Database;
using RootDock.Core.Sessions;

namespace RootDock.Core.Tests;

/// <summary>Sessões de banco de dados: dividir o script, achar o comando do cursor e reconhecer o que é perigoso.</summary>
public sealed class DatabaseTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static SqlStatement One(string sql) => Assert.Single(SqlScript.Split(sql));

    [Fact]
    public void Script_is_split_on_semicolons_outside_text_and_comments()
    {
        var script = "SELECT 'a;b', \"c;d\", `e;f` FROM t; -- fim; aqui\n# outro; comentário\nUPDATE t SET x = 'it''s; ok' /* ; */ WHERE id = 1;\n\n  SELECT 2";
        var parts = SqlScript.Split(script);

        Assert.Equal(
            ["SELECT 'a;b', \"c;d\", `e;f` FROM t", "UPDATE t SET x = 'it''s; ok' /* ; */ WHERE id = 1", "SELECT 2"],
            parts.Select(p => p.Text));
        Assert.Equal(script.IndexOf("UPDATE", StringComparison.Ordinal), parts[1].Start);
        Assert.Equal(["UPDATE", "T", "SET", "X", "WHERE", "ID"], parts[1].Words);
    }

    [Fact]
    public void Script_ignores_empty_commands_and_keeps_backslash_escapes()
    {
        Assert.Empty(SqlScript.Split("  ;; -- nada\n;"));
        Assert.Equal(["SELECT 'a\\';b'", "SELECT 1"], SqlScript.Split("SELECT 'a\\';b'; SELECT 1-- 2").Select(p => p.Text)); // comentário no fim fica de fora
        Assert.Equal("SELECT 1--2", One("SELECT 1--2").Text); // sem espaço não é comentário: é 1 - (-2)
    }

    [Fact]
    public void Delimiter_line_changes_the_separator()
    {
        var script = "DELIMITER //\nCREATE PROCEDURE p()\nBEGIN\n  SELECT 1;\n  SELECT 2;\nEND//\nDELIMITER ;\nCALL p();";
        var parts = SqlScript.Split(script);

        Assert.Equal(2, parts.Count);
        Assert.Equal("CREATE PROCEDURE p()\nBEGIN\n  SELECT 1;\n  SELECT 2;\nEND", parts[0].Text);
        Assert.Equal("CALL p()", parts[1].Text);
    }

    [Fact]
    public void Cursor_picks_the_command_under_it_like_dbeaver()
    {
        var script = "SELECT 1;\n\nSELECT 2\n  FROM t;\nSELECT 3";
        string? At(int offset) => SqlScript.At(script, offset)?.Text;

        Assert.Equal("SELECT 1", At(0));
        Assert.Equal("SELECT 1", At(script.IndexOf(';')));       // logo antes do ponto e vírgula
        Assert.Equal("SELECT 1", At(script.IndexOf(';') + 1));   // logo depois, na mesma linha
        Assert.Equal("SELECT 2\n  FROM t", At(script.IndexOf('\n') + 1)); // linha em branco: o próximo
        Assert.Equal("SELECT 2\n  FROM t", At(script.IndexOf("FROM", StringComparison.Ordinal)));
        Assert.Equal("SELECT 3", At(script.Length));
        Assert.Null(SqlScript.At("  -- só comentário", 3));
    }

    [Theory]
    [InlineData("select * from t", SqlKind.Read)]
    [InlineData("(SELECT 1) UNION (SELECT 2)", SqlKind.Read)]
    [InlineData("SHOW TABLES", SqlKind.Read)]
    [InlineData("explain select 1", SqlKind.Read)]
    [InlineData("WITH x AS (SELECT 1) SELECT * FROM x", SqlKind.Read)]
    [InlineData("WITH x AS (SELECT 1) DELETE FROM t WHERE id IN (SELECT * FROM x)", SqlKind.Write)]
    [InlineData("insert into t values (1)", SqlKind.Write)]
    [InlineData("CALL p()", SqlKind.Write)]
    [InlineData("ALTER TABLE t ADD c INT", SqlKind.Schema)]
    [InlineData("TRUNCATE t", SqlKind.Schema)]
    [InlineData("START TRANSACTION", SqlKind.Transaction)]
    [InlineData("commit", SqlKind.Transaction)]
    [InlineData("USE loja", SqlKind.Session)]
    [InlineData("SET autocommit = 0", SqlKind.Session)]
    public void Commands_are_classified_by_what_they_do(string sql, SqlKind kind) =>
        Assert.Equal(kind, SqlScript.Kind(One(sql)));

    [Theory]
    [InlineData("UPDATE t SET x = 1", true)]
    [InlineData("DELETE FROM t", true)]
    [InlineData("DELETE FROM t LIMIT 10", true)]
    [InlineData("UPDATE t SET nota = 'sem where aqui'", true)]      // WHERE dentro de texto não conta
    [InlineData("UPDATE t SET x = 1 -- where id = 1", true)]         // nem em comentário
    [InlineData("UPDATE t SET x = 1 WHERE id = 1", false)]
    [InlineData("delete from t where id = 1", false)]
    [InlineData("SELECT * FROM t", false)]
    public void Update_and_delete_without_where_are_caught(string sql, bool missing) =>
        Assert.Equal(missing, SqlScript.MissingWhere(One(sql)));

    [Theory]
    [InlineData("DROP TABLE clientes", "DROP")]
    [InlineData("drop database loja", "banco de dados inteiro")]
    [InlineData("TRUNCATE TABLE t", "TRUNCATE")]
    [InlineData("DELETE FROM t", "DELETE sem WHERE")]
    [InlineData("UPDATE t SET x = 1", "UPDATE sem WHERE")]
    [InlineData("ALTER TABLE t DROP COLUMN c", "ALTER com DROP")]
    public void Risky_commands_ask_for_confirmation(string sql, string expected) =>
        Assert.Contains(expected, SqlScript.Risk(One(sql)));

    [Theory]
    [InlineData("SELECT * FROM t WHERE id = 1")]
    [InlineData("UPDATE t SET x = 1 WHERE id = 1")]
    [InlineData("ALTER TABLE t ADD COLUMN c INT")]
    [InlineData("INSERT INTO t VALUES (1)")]
    [InlineData("SELECT 'DROP TABLE t'")]
    public void Ordinary_commands_run_without_confirmation(string sql) =>
        Assert.Null(SqlScript.Risk(One(sql)));

    [Theory]
    [InlineData("SELECT * FROM t", true)]
    [InlineData("SHOW CREATE TABLE t", true)]
    [InlineData("EXPLAIN SELECT * FROM t", true)]
    [InlineData("DESCRIBE t", true)]
    [InlineData("SELECT REPLACE(nome, 'a', 'b') FROM t", true)]
    [InlineData("SELECT * FROM t INTO OUTFILE '/tmp/x'", false)]
    [InlineData("SELECT * FROM t FOR UPDATE", false)]
    [InlineData("SELECT SLEEP(1000)", false)]
    [InlineData("UPDATE t SET x = 1 WHERE id = 1", false)]
    [InlineData("EXPLAIN DELETE FROM t", false)]
    [InlineData("SET autocommit = 1", false)]
    [InlineData("/*! DROP TABLE t */", false)]
    public void Assistant_only_runs_commands_that_just_read(string sql, bool allowed) =>
        Assert.Equal(allowed, SqlScript.IsReadOnly(One(sql)));

    [Fact]
    public void Cell_values_are_shown_like_the_server_writes_them()
    {
        Assert.Null(DatabaseClient.Format(DBNull.Value));
        Assert.Equal("19815.61", DatabaseClient.Format(19815.61m));
        Assert.Equal("2026-12-16", DatabaseClient.Format(new DateTime(2026, 12, 16)));
        Assert.Equal("2026-12-16 09:49:05", DatabaseClient.Format(new DateTime(2026, 12, 16, 9, 49, 5)));
        Assert.Equal("-25:10:00", DatabaseClient.Format(new TimeSpan(-25, -10, 0)));
        Assert.Equal("0x0102FF", DatabaseClient.Format(new byte[] { 1, 2, 255 }));
        Assert.Equal("1", DatabaseClient.Format(true));
    }

    [Fact]
    public void Database_sessions_default_to_the_mysql_port()
    {
        Assert.Equal(3306, SessionEntry.DefaultPort(SessionKind.Database));
        var entry = new SessionEntry { Kind = SessionKind.Database, Host = "banco.exemplo", Port = 3306, Username = "app", Database = "loja" };
        Assert.StartsWith("mysql://", entry.Endpoint);
        Assert.Equal("loja", entry.Clone().Database);
    }

    /// <summary>Contra um MySQL/MariaDB de verdade (ROOTDOCK_DB_TEST=1 e ROOTDOCK_DB_HOST/PORT/USER/PASSWORD).</summary>
    [Fact]
    public async Task Real_server_runs_commands_transactions_and_refuses_writes_when_read_only()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("ROOTDOCK_DB_TEST") == "1", "Servidor MySQL/MariaDB de teste não configurado.");
        var endpoint = new DbEndpoint(
            Environment.GetEnvironmentVariable("ROOTDOCK_DB_HOST") ?? "127.0.0.1",
            int.Parse(Environment.GetEnvironmentVariable("ROOTDOCK_DB_PORT") ?? "3306"),
            Environment.GetEnvironmentVariable("ROOTDOCK_DB_USER") ?? "root",
            Environment.GetEnvironmentVariable("ROOTDOCK_DB_PASSWORD") ?? "",
            null);
        var name = "rootdock_teste_" + Guid.NewGuid().ToString("N")[..8];

        await using var client = new DatabaseClient(endpoint);
        await client.OpenAsync(Ct); // sem servidor, falha aqui, antes de haver o que limpar
        try
        {
            await client.RunAsync($"CREATE DATABASE {name}", 1, Ct);
            await client.RunAsync($"USE {name}", 1, Ct);
            Assert.Equal(name, client.CurrentDatabase);
            await client.RunAsync("CREATE TABLE itens (id INT PRIMARY KEY AUTO_INCREMENT, nome VARCHAR(50) NOT NULL, valor DECIMAL(10,2), criado DATETIME NULL)", 1, Ct);
            var inserted = await client.RunAsync("INSERT INTO itens (nome, valor) VALUES ('café', 19815.61), ('pão', NULL), ('açúcar', 3.5)", 1, Ct);
            Assert.Equal(3, inserted.Affected);

            var all = await client.RunAsync("SELECT id, nome, valor, criado FROM itens ORDER BY id", 2, Ct);
            Assert.Equal(["id", "nome", "valor", "criado"], all.Columns.Select(c => c.Name));
            Assert.Equal(2, all.Rows.Count);
            Assert.True(all.Truncated);
            Assert.Equal(["1", "café", "19815.61", null], all.Rows[0]);

            // Transação manual: ROLLBACK desfaz, e as pendências voltam a zero.
            await client.SetManualCommitAsync(true, Ct);
            Assert.True(client.ManualCommit);
            await client.RunAsync("UPDATE itens SET valor = 1 WHERE id = 1", 1, Ct);
            Assert.Equal(1, client.Pending);
            await client.RollbackAsync(Ct);
            Assert.Equal(0, client.Pending);
            Assert.Equal("19815.61", (await client.RunAsync("SELECT valor FROM itens WHERE id = 1", 1, Ct)).Rows[0][0]);
            await client.SetManualCommitAsync(false, Ct);
            Assert.False(client.ManualCommit);

            var tables = await client.TablesAsync(name, Ct);
            Assert.Equal("itens", Assert.Single(tables).Name);
            var columns = await client.ColumnsAsync(name, "itens", Ct);
            Assert.Equal(["id", "nome", "valor", "criado"], columns.Select(c => c.Name));
            Assert.Equal("PRI", columns[0].Key);
            Assert.False(columns[1].Nullable);
            Assert.Contains(await client.IndexesAsync(name, "itens", Ct), i => i is { Name: "PRIMARY", Unique: true, Columns: "id" });
            Assert.Contains("CREATE TABLE", await client.DefinitionAsync(name, "itens", false, Ct));

            var error = await Assert.ThrowsAsync<MySqlConnector.MySqlException>(() => client.RunAsync("SELECT * FROM nao_existe", 1, Ct));
            Assert.Equal(1146, error.Number);
            Assert.StartsWith("Erro 1146:", client.Dialect.Describe(error));

            // A conexão do assistente: o servidor recusa escrita, não importa o texto do comando.
            await using var reader = new DatabaseClient(endpoint with { Database = name }, readOnly: true);
            await reader.OpenAsync(Ct);
            Assert.Equal("3", (await reader.RunAsync("SELECT COUNT(*) FROM itens", 1, Ct)).Rows[0][0]);
            await Assert.ThrowsAsync<MySqlConnector.MySqlException>(() => reader.RunAsync("DELETE FROM itens", 1, Ct));
            await Assert.ThrowsAsync<MySqlConnector.MySqlException>(() => reader.RunAsync("/*! DELETE FROM itens */", 1, Ct));
            Assert.Equal("3", (await client.RunAsync("SELECT COUNT(*) FROM itens", 1, Ct)).Rows[0][0]);

            // Comando demorado é interrompido.
            var slow = client.RunAsync("SELECT SLEEP(30)", 1, Ct);
            await Task.Delay(500, Ct);
            client.Cancel();
            await Task.WhenAny(slow, Task.Delay(10_000, Ct));
            Assert.True(slow.IsCompleted);
        }
        finally
        {
            await client.RunAsync($"DROP DATABASE IF EXISTS {name}", 1, CancellationToken.None);
        }
    }
}
