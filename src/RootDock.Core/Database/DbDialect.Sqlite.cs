using System.Data.Common;
using Microsoft.Data.Sqlite;

namespace RootDock.Core.Database;

public abstract partial class DbDialect
{
    /// <summary>SQLite: um arquivo local. Não há servidor, usuário, senha nem túnel; há um espaço só, "main".</summary>
    private sealed class SqliteDialect : DbDialect
    {
        public override DbEngine Engine => DbEngine.Sqlite;

        public override string Name => "SQLite";

        public override int DefaultPort => 0;

        public override string Language => "sql";

        /// <summary>O "servidor" é o caminho do arquivo. Ele tem de existir: digitar errado não cria um banco vazio.</summary>
        public override DbConnection Create(DbEndpoint endpoint, bool readOnly) => new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = endpoint.Host,
            Mode = readOnly ? SqliteOpenMode.ReadOnly : SqliteOpenMode.ReadWrite,
            Pooling = false,
            DefaultTimeout = 60,
        }.ConnectionString);

        public override string Table(string space, string table) => Quote(table);

        public override string VersionLabel(string version) => "SQLite " + version;

        public override string CurrentSpaceSql => "SELECT 'main'";

        public override string? UseSql(string space) => null;

        public override bool ChangesSpace(SqlStatement statement) => false;

        public override string RollbackTo(string name) => "ROLLBACK TO " + name;

        public override string SameValue(string column, string parameter) => $"{column} IS {parameter}";

        public override string SpacesSql => "SELECT 'main'";

        public override bool IsSystem(string space) => false;

        public override string TablesSql(string space) =>
            "SELECT name, CASE WHEN type = 'view' THEN 1 ELSE 0 END, NULL, NULL, '' FROM sqlite_master WHERE type IN ('table', 'view') AND name NOT LIKE 'sqlite\\_%' ESCAPE '\\' ORDER BY name";

        public override string ColumnsSql(string space, string table) =>
            $"SELECT name, type, CASE WHEN \"notnull\" = 1 THEN 'NO' ELSE 'YES' END, CASE WHEN pk > 0 THEN 'PRI' ELSE '' END, dflt_value, '', '' FROM pragma_table_info({Literal(table)}) ORDER BY cid";

        public override string IndexesSql(string space, string table) =>
            $"SELECT il.name, CASE WHEN il.\"unique\" = 1 THEN 0 ELSE 1 END, (SELECT group_concat(ii.name, ', ') FROM pragma_index_info(il.name) ii) FROM pragma_index_list({Literal(table)}) il ORDER BY il.name";

        public override string SchemaSql =>
            "SELECT 'main', m.name, p.name, p.type, CASE WHEN p.pk > 0 THEN 'PRI' ELSE '' END FROM sqlite_master m JOIN pragma_table_info(m.name) p " +
            "WHERE m.type IN ('table', 'view') AND m.name NOT LIKE 'sqlite\\_%' ESCAPE '\\' ORDER BY m.name, p.cid";

        public override (string Sql, int Column)? DefinitionSql(string space, string table, bool view) =>
            ($"SELECT sql FROM sqlite_master WHERE name = {Literal(table)}", 0);

        public override IReadOnlyList<DbShortcut> Shortcuts { get; } =
        [
            new(false, "table", "Objetos do arquivo", "tabelas, views, índices e gatilhos, com o comando de criação",
                "SELECT type AS tipo, name AS nome, tbl_name AS tabela, sql FROM sqlite_master ORDER BY type, name"),
            new(false, "gauge", "Verificar integridade", "confere se o arquivo está íntegro (só lê)", "PRAGMA integrity_check"),
            new(false, "key", "Chaves estrangeiras quebradas", "linhas que apontam para um registro que não existe", "PRAGMA foreign_key_check"),
            new(true, "info", "Versão", "versão do SQLite embutido", "SELECT sqlite_version() AS versao"),
            new(true, "options", "Opções de compilação", "com o que este SQLite foi compilado", "PRAGMA compile_options"),
            new(true, "settings", "Arquivos anexados", "o arquivo principal e os anexados (ATTACH)", "PRAGMA database_list"),
        ];

        public override (string Space, string Table)? Source(System.Data.Common.DbColumn column, string? current) =>
            string.IsNullOrEmpty(column.BaseTableName) ? null : ("main", column.BaseTableName);

        /// <summary>O driver já escreve "SQLite Error 1: '...'."; fica só o código e a mensagem.</summary>
        public override string Describe(DbException ex)
        {
            if (ex is not SqliteException sqlite)
            {
                return ex.Message;
            }

            var prefix = $"SQLite Error {sqlite.SqliteErrorCode}: ";
            var message = sqlite.Message.StartsWith(prefix, StringComparison.Ordinal) ? sqlite.Message[prefix.Length..].Trim().TrimEnd('.').Trim('\'') : sqlite.Message;
            return $"Erro {sqlite.SqliteErrorCode}: {message}";
        }

        public override bool AccessDenied(DbException ex) => false;

        public override bool Cancelled(DbException ex) => ex is SqliteException { SqliteErrorCode: 9 };

        public override string? ConnectHint(DbException ex, DbEndpoint endpoint) => ex switch
        {
            SqliteException { SqliteErrorCode: 14 } => $"Não foi possível abrir o arquivo \"{endpoint.Host}\". Confira o caminho e se você tem permissão de leitura e escrita nele.",
            SqliteException { SqliteErrorCode: 26 } => "Este arquivo não é um banco SQLite (ou está criptografado).",
            _ => null,
        };

        public override string AssistantNotes =>
            "Dialeto SQLite: é um arquivo local, sem usuários nem servidor; há um espaço só, \"main\". Nomes entre aspas duplas, LIMIT n, tipos flexíveis, " +
            "datas guardadas como texto ou número. Não existe SHOW nem DESCRIBE: use read_file, sqlite_master e PRAGMA table_info(tabela). ALTER TABLE é limitado.";
    }
}
