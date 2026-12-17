using System.Data.Common;
using Npgsql;
using NpgsqlTypes;

namespace RootDock.Core.Database;

public abstract partial class DbDialect
{
    /// <summary>
    /// PostgreSQL: a conexão é de um banco só, e o que agrupa as tabelas dentro dele é o schema. Por isso o
    /// "espaço" aqui é o schema, e trocar de espaço é mudar o search_path.
    /// </summary>
    private sealed class PostgreSqlDialect : DbDialect
    {
        private const string PrimaryKey =
            "CASE WHEN EXISTS (SELECT 1 FROM pg_index i WHERE i.indrelid = c.oid AND i.indisprimary AND a.attnum = ANY(i.indkey)) THEN 'PRI' ELSE '' END";

        public override DbEngine Engine => DbEngine.PostgreSql;

        public override string Name => "PostgreSQL";

        public override int DefaultPort => 5432;

        public override string Language => "pgsql";

        public override string Spaces => "Schemas";

        public override string Space => "schema";

        public override DbConnection Create(DbEndpoint endpoint, bool readOnly) => new NpgsqlConnection(new NpgsqlConnectionStringBuilder
        {
            Host = endpoint.Host,
            Port = endpoint.Port,
            Username = endpoint.User,
            Password = endpoint.Password,
            Database = string.IsNullOrEmpty(endpoint.Database) ? "postgres" : endpoint.Database,
            SslMode = SslMode.Prefer,
            Pooling = false,
            Timeout = 15,
            CommandTimeout = readOnly ? 60 : 0,
            KeepAlive = 30,
            ApplicationName = "RootDock",
            IncludeErrorDetail = true,
        }.ConnectionString);

        public override string CurrentSpaceSql => "SELECT current_schema()";

        public override string? UseSql(string space) => "SET search_path TO " + Quote(space);

        public override bool ChangesSpace(SqlStatement statement) => statement.First == "SET" && statement.Words.Contains("SEARCH_PATH");

        public override IReadOnlyList<string> ReadOnlySetup => ["SET default_transaction_read_only = on", "SET statement_timeout = 60000"];

        public override void Bind(DbCommand command, IReadOnlyList<string?> values)
        {
            for (var i = 0; i < values.Count; i++)
            {
                // Tipo "desconhecido": o valor vai como texto e o servidor converte para o tipo da coluna.
                command.Parameters.Add(new NpgsqlParameter { ParameterName = "p" + i, Value = (object?)values[i] ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Unknown });
            }
        }

        public override string SpacesSql =>
            "SELECT nspname FROM pg_namespace WHERE nspname NOT LIKE 'pg\\_toast%' AND nspname NOT LIKE 'pg\\_temp%' ORDER BY nspname";

        public override bool IsSystem(string space) => space is "pg_catalog" or "information_schema";

        public override string TablesSql(string space) =>
            "SELECT c.relname, CASE WHEN c.relkind IN ('v', 'm') THEN 1 ELSE 0 END, CASE WHEN c.reltuples < 0 THEN NULL ELSE c.reltuples::bigint END, " +
            "CASE WHEN c.relkind IN ('r', 'p', 'm') THEN pg_total_relation_size(c.oid) END, COALESCE(obj_description(c.oid, 'pg_class'), '') " +
            $"FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace WHERE n.nspname = {Literal(space)} AND c.relkind IN ('r', 'p', 'v', 'm') ORDER BY c.relname";

        public override string ColumnsSql(string space, string table) =>
            "SELECT a.attname, format_type(a.atttypid, a.atttypmod), CASE WHEN a.attnotnull THEN 'NO' ELSE 'YES' END, " + PrimaryKey + ", " +
            "pg_get_expr(d.adbin, d.adrelid), CASE WHEN a.attidentity <> '' THEN 'identity' WHEN a.attgenerated <> '' THEN 'generated' ELSE '' END, COALESCE(col_description(c.oid, a.attnum), '') " +
            "FROM pg_attribute a JOIN pg_class c ON c.oid = a.attrelid JOIN pg_namespace n ON n.oid = c.relnamespace " +
            "LEFT JOIN pg_attrdef d ON d.adrelid = a.attrelid AND d.adnum = a.attnum " +
            $"WHERE n.nspname = {Literal(space)} AND c.relname = {Literal(table)} AND a.attnum > 0 AND NOT a.attisdropped ORDER BY a.attnum";

        public override string IndexesSql(string space, string table) =>
            "SELECT indexname, CASE WHEN indexdef LIKE 'CREATE UNIQUE%' THEN 0 ELSE 1 END, substring(indexdef from '\\((.*)\\)') FROM pg_indexes " +
            $"WHERE schemaname = {Literal(space)} AND tablename = {Literal(table)} ORDER BY indexname";

        public override string SchemaSql =>
            "SELECT n.nspname, c.relname, a.attname, format_type(a.atttypid, a.atttypmod), " + PrimaryKey + " " +
            "FROM pg_attribute a JOIN pg_class c ON c.oid = a.attrelid JOIN pg_namespace n ON n.oid = c.relnamespace " +
            "WHERE c.relkind IN ('r', 'p', 'v', 'm') AND a.attnum > 0 AND NOT a.attisdropped AND n.nspname NOT IN ('pg_catalog', 'information_schema') " +
            "AND n.nspname NOT LIKE 'pg\\_toast%' AND n.nspname NOT LIKE 'pg\\_temp%' ORDER BY n.nspname, c.relname, a.attnum";

        public override (string Sql, int Column)? DefinitionSql(string space, string table, bool view) =>
            view ? ($"SELECT pg_get_viewdef({Literal(Table(space, table))}::regclass, true)", 0) : null;

        public override string? UsersSql =>
            "SELECT rolname, CASE WHEN rolsuper THEN 'superusuário' WHEN rolcanlogin THEN 'login' ELSE 'grupo' END FROM pg_roles WHERE rolname NOT LIKE 'pg\\_%' ORDER BY rolname";

        public override string UserDetailSql(string name, string detail) =>
            "SELECT table_schema AS schema, table_name AS tabela, string_agg(privilege_type, ', ' ORDER BY privilege_type) AS privilegios " +
            $"FROM information_schema.role_table_grants WHERE grantee = {Literal(name)} GROUP BY table_schema, table_name ORDER BY 1, 2";

        public override bool Forbidden(DbException ex) => ex is PostgresException { SqlState: "42501" };

        public override IReadOnlyList<DbShortcut> Shortcuts { get; } =
        [
            new(false, "sessions", "Sessões", "quem está conectado e o que está rodando",
                "SELECT pid, usename AS usuario, datname AS banco, client_addr AS origem, state AS estado, now() - query_start AS duracao, wait_event_type AS esperando, query AS comando FROM pg_stat_activity WHERE backend_type = 'client backend' ORDER BY query_start"),
            new(false, "lock", "Transações abertas", "sessões com transação em andamento",
                "SELECT pid, usename AS usuario, datname AS banco, state AS estado, now() - xact_start AS aberta_ha, query AS ultimo_comando FROM pg_stat_activity WHERE xact_start IS NOT NULL AND pid <> pg_backend_pid() ORDER BY xact_start"),
            new(false, "lock", "Bloqueios em espera", "quem está esperando um bloqueio e de quem",
                "SELECT a.pid, a.usename AS usuario, pg_blocking_pids(a.pid) AS bloqueado_por, now() - a.query_start AS esperando_ha, a.query AS comando FROM pg_stat_activity a WHERE cardinality(pg_blocking_pids(a.pid)) > 0"),
            new(false, "size", "Tamanho dos bancos", "espaço ocupado por banco",
                "SELECT datname AS banco, pg_size_pretty(pg_database_size(datname)) AS tamanho FROM pg_database WHERE NOT datistemplate ORDER BY pg_database_size(datname) DESC"),
            new(false, "table", "Maiores tabelas", "as 50 tabelas que mais ocupam espaço",
                "SELECT schemaname AS schema, relname AS tabela, n_live_tup AS linhas_aprox, pg_size_pretty(pg_table_size(relid)) AS dados, pg_size_pretty(pg_indexes_size(relid)) AS indices, pg_size_pretty(pg_total_relation_size(relid)) AS total FROM pg_stat_user_tables ORDER BY pg_total_relation_size(relid) DESC LIMIT 50"),
            new(false, "key", "Meus privilégios", "o que este usuário pode fazer nas tabelas",
                "SELECT table_schema AS schema, table_name AS tabela, string_agg(privilege_type, ', ' ORDER BY privilege_type) AS privilegios FROM information_schema.role_table_grants WHERE grantee = current_user GROUP BY table_schema, table_name ORDER BY 1, 2"),
            new(false, "options", "Configuração do servidor", "parâmetros em vigor",
                "SELECT name AS parametro, setting AS valor, unit AS unidade, short_desc AS descricao FROM pg_settings ORDER BY name"),
            new(false, "gauge", "Estatísticas dos bancos", "conexões, transações e leituras por banco",
                "SELECT datname AS banco, numbackends AS conexoes, xact_commit AS commits, xact_rollback AS rollbacks, blks_read AS blocos_lidos, blks_hit AS blocos_em_cache, deadlocks FROM pg_stat_database WHERE datname IS NOT NULL ORDER BY datname"),
            new(true, "info", "Versão", "versão completa do servidor", "SELECT version() AS versao"),
            new(true, "database", "Bancos do servidor", "todos os bancos deste servidor (cada um é uma sessão)",
                "SELECT datname AS banco, pg_get_userbyid(datdba) AS dono, pg_encoding_to_char(encoding) AS codificacao, datcollate AS collation FROM pg_database WHERE NOT datistemplate ORDER BY datname"),
            new(true, "puzzle", "Extensões", "extensões instaladas neste banco", "SELECT extname AS extensao, extversion AS versao FROM pg_extension ORDER BY extname"),
        ];

        public override string Describe(DbException ex) => ex is PostgresException pg
            ? $"Erro {pg.SqlState}: {pg.MessageText}" + (string.IsNullOrEmpty(pg.Detail) ? "" : "\n" + pg.Detail) + (string.IsNullOrEmpty(pg.Hint) ? "" : "\nDica: " + pg.Hint)
            : ex.InnerException is { } inner ? inner.Message : ex.Message;

        public override bool AccessDenied(DbException ex) => ex is PostgresException { SqlState: "28P01" or "28000" };

        public override bool Cancelled(DbException ex) => ex is PostgresException { SqlState: "57014" };

        public override string? ConnectHint(DbException ex, DbEndpoint endpoint) => ex switch
        {
            PostgresException { SqlState: "3D000" } => $"O banco \"{endpoint.Database ?? "postgres"}\" não existe neste servidor.",
            PostgresException { SqlState: "42501" } => $"Este usuário não tem acesso ao banco \"{endpoint.Database ?? "postgres"}\".",
            PostgresException => null,
            NpgsqlException { InnerException: System.Net.Sockets.SocketException or TimeoutException or IOException } => Unreachable(endpoint),
            _ => null,
        };

        public override string AssistantNotes =>
            "Dialeto PostgreSQL: nomes entre aspas duplas só quando têm maiúsculas ou caracteres especiais; LIMIT n; não existe SHOW CREATE TABLE nem DESCRIBE " +
            "(use read_file, information_schema.columns e pg_indexes). A conexão é de UM banco; o que a árvore lista são os schemas dele, e o \"USE\" daqui é " +
            "SET search_path. Comando de estrutura entra na transação (dá para desfazer com ROLLBACK). Depois de um erro dentro de uma transação, " +
            "tudo falha até o ROLLBACK. Use EXPLAIN sem ANALYZE para ver o plano: EXPLAIN ANALYZE executa o comando.";
    }
}
