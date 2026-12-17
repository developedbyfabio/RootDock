using System.Data.Common;
using MySqlConnector;

namespace RootDock.Core.Database;

public abstract partial class DbDialect
{
    private sealed class MySqlDialect : DbDialect
    {
        public override DbEngine Engine => DbEngine.MySql;

        public override string Name => "MySQL/MariaDB";

        public override int DefaultPort => 3306;

        public override string Language => "mysql";

        public override DbConnection Create(DbEndpoint endpoint, bool readOnly) => new MySqlConnection(new MySqlConnectionStringBuilder
        {
            Server = endpoint.Host,
            Port = (uint)endpoint.Port,
            UserID = endpoint.User,
            Password = endpoint.Password,
            Database = endpoint.Database ?? "",
            SslMode = MySqlSslMode.Preferred,
            AllowPublicKeyRetrieval = true,
            AllowUserVariables = true,
            ConvertZeroDateTime = true,
            Pooling = false,
            ConnectionTimeout = 15,
            DefaultCommandTimeout = 0,
            Keepalive = 30,
            ApplicationName = "RootDock",
        }.ConnectionString);

        public override string Quote(string name) => "`" + name.Replace("`", "``", StringComparison.Ordinal) + "`";

        public override string Literal(string value) => "'" + value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("'", "''", StringComparison.Ordinal) + "'";

        public override string VersionLabel(string version) => (version.Contains("MariaDB", StringComparison.OrdinalIgnoreCase) ? "MariaDB " : "MySQL ") + version.Split('-')[0];

        public override string CurrentSpaceSql => "SELECT DATABASE()";

        public override string? UseSql(string space) => "USE " + Quote(space);

        // Consulta que não termina não segura o servidor: 60 s (cada servidor tem a sua variável; a que não existir é ignorada).
        public override IReadOnlyList<string> ReadOnlySetup => ["SET SESSION TRANSACTION READ ONLY", "SET SESSION max_statement_time = 60", "SET SESSION max_execution_time = 60000"];

        public override bool NativeAutocommit => true;

        public override bool DdlCommits => true;

        public override string Begin => "START TRANSACTION";

        public override string SameValue(string column, string parameter) => $"{column} <=> {parameter}";

        public override string OneRow => " LIMIT 1";

        public override string SpacesSql => "SHOW DATABASES";

        public override bool IsSystem(string space) => space is "information_schema" or "performance_schema" or "mysql" or "sys";

        public override string TablesSql(string space) =>
            "SELECT TABLE_NAME, TABLE_TYPE LIKE '%VIEW%', TABLE_ROWS, DATA_LENGTH + INDEX_LENGTH, TABLE_COMMENT FROM information_schema.TABLES " +
            $"WHERE TABLE_SCHEMA = {Literal(space)} ORDER BY TABLE_NAME";

        public override string ColumnsSql(string space, string table) =>
            "SELECT COLUMN_NAME, COLUMN_TYPE, IS_NULLABLE, COLUMN_KEY, COLUMN_DEFAULT, EXTRA, COLUMN_COMMENT FROM information_schema.COLUMNS " +
            $"WHERE TABLE_SCHEMA = {Literal(space)} AND TABLE_NAME = {Literal(table)} ORDER BY ORDINAL_POSITION";

        public override string IndexesSql(string space, string table) =>
            "SELECT INDEX_NAME, MIN(NON_UNIQUE), GROUP_CONCAT(COLUMN_NAME ORDER BY SEQ_IN_INDEX SEPARATOR ', ') FROM information_schema.STATISTICS " +
            $"WHERE TABLE_SCHEMA = {Literal(space)} AND TABLE_NAME = {Literal(table)} GROUP BY INDEX_NAME ORDER BY INDEX_NAME";

        public override string SchemaSql =>
            "SELECT TABLE_SCHEMA, TABLE_NAME, COLUMN_NAME, COLUMN_TYPE, COLUMN_KEY FROM information_schema.COLUMNS " +
            "WHERE TABLE_SCHEMA NOT IN ('information_schema', 'performance_schema', 'mysql', 'sys') ORDER BY TABLE_SCHEMA, TABLE_NAME, ORDINAL_POSITION";

        public override (string Sql, int Column)? DefinitionSql(string space, string table, bool view) =>
            ($"SHOW CREATE {(view ? "VIEW" : "TABLE")} {Table(space, table)}", 1);

        public override string? UsersSql => "SELECT User, CONCAT('@', Host) FROM mysql.user ORDER BY User, Host";

        public override string UserDetailSql(string name, string detail) => $"SHOW GRANTS FOR {Literal(name)}@{Literal(detail.TrimStart('@'))}";

        public override bool Forbidden(DbException ex) => ex is MySqlException { Number: 1142 or 1044 or 1045 };

        public override IReadOnlyList<DbShortcut> Shortcuts { get; } =
        [
            new(false, "sessions", "Sessões", "quem está conectado e o que está rodando", "SHOW FULL PROCESSLIST"),
            new(false, "lock", "Transações abertas", "transações InnoDB em andamento",
                "SELECT trx_id, trx_state, trx_started, TIMESTAMPDIFF(SECOND, trx_started, NOW()) AS segundos, trx_mysql_thread_id AS sessao, trx_rows_modified AS linhas_alteradas, trx_query FROM information_schema.INNODB_TRX ORDER BY trx_started"),
            new(false, "size", "Tamanho dos bancos", "espaço de dados e índices por banco",
                "SELECT TABLE_SCHEMA AS banco, COUNT(*) AS tabelas, ROUND(SUM(DATA_LENGTH) / 1048576, 1) AS dados_mb, ROUND(SUM(INDEX_LENGTH) / 1048576, 1) AS indices_mb, ROUND(SUM(DATA_LENGTH + INDEX_LENGTH) / 1048576, 1) AS total_mb FROM information_schema.TABLES WHERE TABLE_TYPE = 'BASE TABLE' GROUP BY TABLE_SCHEMA ORDER BY SUM(DATA_LENGTH + INDEX_LENGTH) DESC"),
            new(false, "table", "Maiores tabelas", "as 50 tabelas que mais ocupam espaço",
                "SELECT TABLE_SCHEMA AS banco, TABLE_NAME AS tabela, ENGINE AS motor, TABLE_ROWS AS linhas_aprox, ROUND(DATA_LENGTH / 1048576, 1) AS dados_mb, ROUND(INDEX_LENGTH / 1048576, 1) AS indices_mb, ROUND((DATA_LENGTH + INDEX_LENGTH) / 1048576, 1) AS total_mb FROM information_schema.TABLES WHERE TABLE_TYPE = 'BASE TABLE' AND TABLE_SCHEMA NOT IN ('information_schema', 'performance_schema', 'mysql', 'sys') ORDER BY DATA_LENGTH + INDEX_LENGTH DESC LIMIT 50"),
            new(false, "key", "Meus privilégios", "o que este usuário pode fazer", "SHOW GRANTS"),
            new(false, "options", "Variáveis do servidor", "configuração em vigor", "SHOW GLOBAL VARIABLES"),
            new(false, "gauge", "Status do servidor", "contadores desde que o servidor subiu", "SHOW GLOBAL STATUS"),
            new(true, "settings", "Motores de armazenamento", "InnoDB, MyISAM...", "SHOW ENGINES"),
            new(true, "font", "Conjuntos de caracteres", "charsets disponíveis", "SHOW CHARACTER SET"),
            new(true, "sort", "Collations", "regras de ordenação e comparação", "SHOW COLLATION"),
            new(true, "puzzle", "Plugins", "extensões carregadas no servidor", "SHOW PLUGINS"),
        ];

        public override string Describe(DbException ex) => ex is MySqlException sql ? $"Erro {sql.Number}: {sql.Message}" : ex.Message;

        public override bool AccessDenied(DbException ex) => ex is MySqlException { ErrorCode: MySqlErrorCode.AccessDenied };

        public override bool Cancelled(DbException ex) => ex is MySqlException { ErrorCode: MySqlErrorCode.QueryInterrupted };

        public override string? ConnectHint(DbException ex, DbEndpoint endpoint) => (ex as MySqlException)?.ErrorCode switch
        {
            MySqlErrorCode.UnknownDatabase => $"O banco \"{endpoint.Database}\" não existe neste servidor (ou este usuário não o enxerga).",
            MySqlErrorCode.DatabaseAccessDenied => $"Este usuário não tem acesso ao banco \"{endpoint.Database}\".",
            MySqlErrorCode.UnableToConnectToHost => Unreachable(endpoint),
            _ => null,
        };

        public override string AssistantNotes =>
            "Dialeto MySQL/MariaDB: nomes entre crases, LIMIT n, SHOW CREATE TABLE, SHOW INDEX, information_schema. " +
            "Comando de estrutura (CREATE, ALTER, DROP) grava na hora e encerra a transação aberta.";
    }
}
