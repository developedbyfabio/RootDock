using System.Data.Common;
using RootDock.Core.Database;
using RootDock.Core.Sessions;

namespace RootDock.Core.Tests;

/// <summary>O que muda de um banco para o outro: dividir o script, escrever nomes e a transação manual feita pelo cliente.</summary>
public sealed class DatabaseEngineTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void Hash_is_a_comment_only_in_mysql()
    {
        Assert.Single(SqlScript.Split("SELECT 1 # resto; aqui", DbEngine.MySql));
        Assert.Equal(2, SqlScript.Split("SELECT 1 # resto; aqui", DbEngine.PostgreSql).Count);
        Assert.Single(SqlScript.Split("SELECT * FROM #temporaria WHERE a = 1", DbEngine.SqlServer));
    }

    [Fact]
    public void Sql_server_scripts_split_on_go_and_keep_bracket_names_whole()
    {
        var parts = SqlScript.Split("SELECT [a;b] FROM [dbo].[t]\nGO\nUPDATE t SET x = 1\n  go  \nSELECT 'GO'\n", DbEngine.SqlServer);
        Assert.Equal(3, parts.Count);
        Assert.Equal("SELECT [a;b] FROM [dbo].[t]", parts[0].Text);
        Assert.Equal("UPDATE", parts[1].First);
        Assert.Equal("SELECT 'GO'", parts[2].Text);
        Assert.Single(SqlScript.Split("SELECT 1\nGO\n", DbEngine.MySql)); // fora do SQL Server, GO é texto comum
    }

    [Fact]
    public void Postgres_dollar_quoted_bodies_are_one_command()
    {
        var script = "CREATE FUNCTION f() RETURNS int AS $corpo$ BEGIN PERFORM 1; RETURN 2; END; $corpo$ LANGUAGE plpgsql; SELECT $$a;b$$; SELECT $1";
        var parts = SqlScript.Split(script, DbEngine.PostgreSql);
        Assert.Equal(3, parts.Count);
        Assert.EndsWith("LANGUAGE plpgsql", parts[0].Text);
        Assert.Equal("SELECT $$a;b$$", parts[1].Text);
    }

    [Fact]
    public void Statement_at_the_cursor_follows_the_engine()
    {
        var script = "SELECT 1\nGO\nSELECT 2\nGO";
        Assert.Equal("SELECT 2", SqlScript.At(script, script.IndexOf("2", StringComparison.Ordinal), DbEngine.SqlServer)?.Text);
    }

    [Theory]
    [InlineData("MERGE INTO t USING s ON 1 = 1 WHEN MATCHED THEN UPDATE SET a = 1")]
    [InlineData("EXEC sp_configure")]
    [InlineData("COPY t FROM '/tmp/x'")]
    [InlineData("SELECT pg_sleep(100)")]
    [InlineData("SELECT * INTO copia FROM t")]
    [InlineData("WAITFOR DELAY '00:10:00'")]
    [InlineData("SELECT * FROM OPENROWSET('x', 'y', 'z')")]
    [InlineData("SELECT nextval('s')")]
    [InlineData("VACUUM")]
    public void Commands_that_change_or_hold_the_server_are_not_read_only(string sql)
    {
        Assert.False(SqlScript.IsReadOnly(Assert.Single(SqlScript.Split(sql, DbEngine.PostgreSql))));
    }

    [Fact]
    public void Each_engine_writes_names_and_text_its_own_way()
    {
        Assert.Equal("`a``b`", DbDialect.For(DbEngine.MySql).Quote("a`b"));
        Assert.Equal("'it''s \\\\ ok'", DbDialect.For(DbEngine.MySql).Literal("it's \\ ok"));
        Assert.Equal("\"a\"\"b\"", DbDialect.For(DbEngine.PostgreSql).Quote("a\"b"));
        Assert.Equal("'it''s \\ ok'", DbDialect.For(DbEngine.PostgreSql).Literal("it's \\ ok"));
        Assert.Equal("[a]]b]", DbDialect.For(DbEngine.SqlServer).Quote("a]b"));
        Assert.Equal("N'it''s'", DbDialect.For(DbEngine.SqlServer).Literal("it's"));

        Assert.Equal("`loja`.`itens`", DbDialect.For(DbEngine.MySql).Table("loja", "itens"));
        Assert.Equal("\"public\".\"itens\"", DbDialect.For(DbEngine.PostgreSql).Table("public", "itens"));
        Assert.Equal("[loja].[vendas].[itens]", DbDialect.For(DbEngine.SqlServer).Table("loja", "vendas.itens"));
        Assert.Equal("[loja].[dbo].[itens]", DbDialect.For(DbEngine.SqlServer).Table("loja", "itens"));
        Assert.Equal("\"itens\"", DbDialect.For(DbEngine.Sqlite).Table("main", "itens"));
        Assert.Equal("itens", DbDialect.For(DbEngine.SqlServer).ShortName("dbo.itens"));
        Assert.Equal("vendas.itens", DbDialect.For(DbEngine.SqlServer).ShortName("vendas.itens"));

        Assert.Equal("SELECT TOP 200 * FROM [t]", DbDialect.For(DbEngine.SqlServer).SelectTop("[t]", 200));
        Assert.Equal("SELECT * FROM \"t\" LIMIT 200", DbDialect.For(DbEngine.PostgreSql).SelectTop("\"t\"", 200));
        Assert.Equal(" LIMIT 1", DbDialect.For(DbEngine.MySql).OneRow);
        Assert.Equal("", DbDialect.For(DbEngine.PostgreSql).OneRow);
        Assert.Null(DbDialect.For(DbEngine.Sqlite).UseSql("main"));
    }

    [Fact]
    public void Every_engine_has_its_port_language_and_shortcuts()
    {
        Assert.Equal([3306, 5432, 1433, 0], Enum.GetValues<DbEngine>().Select(e => DbDialect.For(e).DefaultPort));
        Assert.Equal(["mysql", "pgsql", "sql", "sql"], Enum.GetValues<DbEngine>().Select(e => DbDialect.For(e).Language));
        foreach (var engine in Enum.GetValues<DbEngine>())
        {
            var dialect = DbDialect.For(engine);
            Assert.Equal(engine, dialect.Engine);
            Assert.NotEmpty(dialect.Shortcuts);
            Assert.Contains(dialect.Shortcuts, s => s.System);
            Assert.All(dialect.Shortcuts, s =>
            {
                // Atalho de dois cliques nunca altera nada.
                var statement = Assert.Single(SqlScript.Split(s.Sql, engine));
                Assert.True(SqlScript.IsReadOnly(statement) || statement.First == "PRAGMA", s.Name);
            });
        }
    }

    [Fact]
    public void Session_addresses_show_the_engine()
    {
        Assert.Equal("postgres://app@pg.exemplo", new SessionEntry { Kind = SessionKind.Database, DatabaseEngine = DbEngine.PostgreSql, Host = "pg.exemplo", Port = 5432, Username = "app" }.Endpoint);
        Assert.Equal("sqlserver://sql.exemplo:1444", new SessionEntry { Kind = SessionKind.Database, DatabaseEngine = DbEngine.SqlServer, Host = "sql.exemplo", Port = 1444 }.Endpoint);
        Assert.Equal("sqlite: loja.db", new SessionEntry { Kind = SessionKind.Database, DatabaseEngine = DbEngine.Sqlite, Host = @"C:\dados\loja.db" }.Endpoint);
        Assert.Equal(DbEngine.MySql, new SessionEntry { Kind = SessionKind.Database }.DatabaseEngine); // sessões antigas continuam MySQL
    }

    [Fact]
    public void Values_from_other_engines_are_shown_as_text()
    {
        Assert.Equal("2026-12-16", DatabaseClient.Format(new DateOnly(2026, 12, 16)));
        Assert.Equal("09:49:05", DatabaseClient.Format(new TimeOnly(9, 49, 5)));
        Assert.Equal("{1,2,NULL}", DatabaseClient.Format(new int?[] { 1, 2, null }));
        Assert.Equal("2026-12-16 09:49:05 -03:00", DatabaseClient.Format(new DateTimeOffset(2026, 12, 16, 9, 49, 5, TimeSpan.FromHours(-3))));
    }

    /// <summary>SQLite roda dentro do processo: exercita de verdade o cliente genérico e a transação manual feita pelo cliente.</summary>
    [Fact]
    public async Task Sqlite_file_runs_edits_and_manual_transactions()
    {
        var path = Path.Combine(Path.GetTempPath(), "rootdock-teste-" + Guid.NewGuid().ToString("N") + ".db");
        await File.WriteAllBytesAsync(path, [], Ct); // um arquivo vazio é um banco SQLite vazio
        var endpoint = new DbEndpoint(path, 0, "", "", null) { Engine = DbEngine.Sqlite };
        try
        {
            await using (var client = new DatabaseClient(endpoint))
            {
                await client.OpenAsync(Ct);
                var dialect = client.Dialect;
                Assert.StartsWith("SQLite 3", client.Product);
                Assert.Equal("main", client.CurrentDatabase);
                Assert.Equal(["main"], await client.DatabasesAsync(Ct));

                await client.RunAsync("CREATE TABLE itens (id INTEGER PRIMARY KEY, nome TEXT NOT NULL, valor REAL, obs TEXT)", 1, Ct);
                await client.RunAsync("CREATE UNIQUE INDEX itens_nome ON itens (nome)", 1, Ct);
                var inserted = await client.RunAsync("INSERT INTO itens (nome, valor) VALUES ('café', 1.5), ('pão', 2), ('it''s', NULL)", 1, Ct);
                Assert.Equal(3, inserted.Affected);
                Assert.False(client.ManualCommit);
                Assert.Equal(0, client.Pending);

                // O resultado sabe de que tabela veio e qual é a chave: é o que libera a edição de células.
                var all = await client.RunAsync("SELECT id, nome, valor, obs FROM itens ORDER BY id", 2, Ct);
                Assert.True(all.Truncated);
                Assert.Equal(2, all.Rows.Count);
                Assert.Equal(["1", "café", "1.5", null], all.Rows[0]);
                Assert.NotNull(all.Source);
                Assert.Equal(("main", "itens"), (all.Source.Database, all.Source.Table));
                Assert.Equal([0], all.Source.KeyColumns);
                Assert.Null((await client.RunAsync("SELECT COUNT(*) FROM itens", 1, Ct)).Source);

                // Estrutura, como a lateral lê.
                var table = Assert.Single(await client.TablesAsync("main", Ct));
                Assert.Equal(("itens", false), (table.Name, table.IsView));
                var columns = await client.ColumnsAsync("main", "itens", Ct);
                Assert.Equal(["id", "nome", "valor", "obs"], columns.Select(c => c.Name));
                Assert.Equal("PRI", columns[0].Key);
                Assert.False(columns[1].Nullable);
                Assert.Contains(await client.IndexesAsync("main", "itens", Ct), i => i is { Name: "itens_nome", Unique: true, Columns: "nome" });
                Assert.StartsWith("CREATE TABLE itens", await client.DefinitionAsync("main", "itens", false, Ct));
                var schema = await client.RunAsync(dialect.SchemaSql, 100, Ct);
                Assert.Contains(schema.Rows, r => r is ["main", "itens", "id", "INTEGER", "PRI"]);

                // Edição de célula: por chave e pelo valor que estava na tela (inclusive NULL).
                var name = dialect.Table("main", "itens");
                var update = $"UPDATE {name} SET {dialect.Quote("obs")} = @p0 WHERE {dialect.Quote("id")} = @p1 AND {dialect.SameValue(dialect.Quote("obs"), "@p2")}";
                Assert.Equal(1, await client.ExecuteAsync(update, ["novo", "3", null], Ct));
                Assert.Equal(0, await client.ExecuteAsync(update, ["outro", "3", null], Ct)); // já não é mais NULL: ninguém sobrescreve às cegas

                // Transação manual feita pelo cliente: abre na primeira escrita, conta as pendências, desfaz e grava.
                await client.SetManualCommitAsync(true, Ct);
                Assert.True(client.ManualCommit);
                await client.RunAsync("SELECT 1", 1, Ct);
                Assert.Equal(0, client.Pending);
                await client.RunAsync("UPDATE itens SET valor = 99", 1, Ct);
                Assert.Equal(1, client.Pending);
                await client.RollbackAsync(Ct);
                Assert.Equal(0, client.Pending);
                Assert.Equal("1.5", (await client.RunAsync("SELECT valor FROM itens WHERE id = 1", 1, Ct)).Rows[0][0]);

                // Edição dentro da transação: o SAVEPOINT desfaz só ela.
                await client.EnsureTransactionAsync(Ct);
                await client.ExecuteAsync(dialect.Savepoint("rootdock_edicao"), [], Ct);
                await client.ExecuteAsync(update.Replace("@p2", "@p2", StringComparison.Ordinal), ["x", "1", null], Ct);
                await client.ExecuteAsync(dialect.RollbackTo("rootdock_edicao"), [], Ct);
                await client.RunAsync("UPDATE itens SET valor = 7 WHERE id = 2", 1, Ct);
                await client.CommitAsync(Ct);
                Assert.Equal(0, client.Pending);
                Assert.Equal([null, "7"], (await client.RunAsync("SELECT obs, valor FROM itens WHERE id < 3 ORDER BY id", 5, Ct)).Rows.Select(r => r[0] ?? r[1]).Select((v, i) => i == 0 ? null : v).ToArray());
                await client.CommitAsync(Ct); // sem transação aberta: não faz nada (e não dá erro)
                await client.SetManualCommitAsync(false, Ct);
                Assert.False(client.ManualCommit);

                var error = await Assert.ThrowsAnyAsync<DbException>(() => client.RunAsync("SELECT * FROM nao_existe", 1, Ct));
                Assert.Contains("nao_existe", dialect.Describe(error), StringComparison.Ordinal);
            }

            // A conexão do assistente: o arquivo é aberto somente leitura.
            await using (var reader = new DatabaseClient(endpoint, readOnly: true))
            {
                await reader.OpenAsync(Ct);
                Assert.Equal("3", (await reader.RunAsync("SELECT COUNT(*) FROM itens", 1, Ct)).Rows[0][0]);
                await Assert.ThrowsAnyAsync<DbException>(() => reader.RunAsync("UPDATE itens SET valor = 0", 1, Ct));
                Assert.Equal("7", (await reader.RunAsync("SELECT valor FROM itens WHERE id = 2", 1, Ct)).Rows[0][0]);
            }

            // Caminho errado não cria um banco vazio no lugar.
            var missing = endpoint with { Host = path + ".nao-existe" };
            await using var nothing = new DatabaseClient(missing);
            var refused = await Assert.ThrowsAnyAsync<DbException>(() => nothing.OpenAsync(Ct));
            Assert.NotNull(DbDialect.For(DbEngine.Sqlite).ConnectHint(refused, missing));
            Assert.False(File.Exists(missing.Host));
        }
        finally
        {
            File.Delete(path);
        }
    }
}
