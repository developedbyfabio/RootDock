using System.Data;
using System.Data.Common;
using Microsoft.Data.SqlClient;

namespace RootDock.Core.Database;

public abstract partial class DbDialect
{
    /// <summary>
    /// SQL Server: o espaço é o banco, e dentro dele a tabela é sempre "schema.tabela" (dbo.Clientes).
    /// Não há modo somente leitura por sessão, então as consultas do assistente rodam numa transação que é desfeita.
    /// </summary>
    private sealed class SqlServerDialect : DbDialect
    {
        private const string TypeName =
            "t.name + CASE WHEN t.name IN ('varchar', 'char', 'varbinary', 'binary') THEN '(' + CASE WHEN c.max_length = -1 THEN 'max' ELSE CAST(c.max_length AS varchar(10)) END + ')' " +
            "WHEN t.name IN ('nvarchar', 'nchar') THEN '(' + CASE WHEN c.max_length = -1 THEN 'max' ELSE CAST(c.max_length / 2 AS varchar(10)) END + ')' " +
            "WHEN t.name IN ('decimal', 'numeric') THEN '(' + CAST(c.precision AS varchar(10)) + ',' + CAST(c.scale AS varchar(10)) + ')' ELSE '' END";

        public override DbEngine Engine => DbEngine.SqlServer;

        public override string Name => "SQL Server";

        public override int DefaultPort => 1433;

        public override string Language => "sql";

        public override DbConnection Create(DbEndpoint endpoint, bool readOnly)
        {
            var builder = new SqlConnectionStringBuilder
            {
                // Com \ (instância nomeada) ou sem porta, quem resolve o endereço é o próprio cliente.
                DataSource = endpoint.Host.Contains('\\') || endpoint.Port <= 0 ? endpoint.Host : $"{endpoint.Host},{endpoint.Port}",
                InitialCatalog = endpoint.Database ?? "",
                Encrypt = SqlConnectionEncryptOption.Optional,
                TrustServerCertificate = true, // servidor interno costuma ter certificado próprio
                Pooling = false,
                ConnectTimeout = 15,
                CommandTimeout = readOnly ? 60 : 0,
                ApplicationName = "RootDock",
            };
            if (string.IsNullOrEmpty(endpoint.User))
            {
                builder.IntegratedSecurity = true; // sem usuário = a conta do Windows
            }
            else
            {
                builder.UserID = endpoint.User;
                builder.Password = endpoint.Password;
            }

            return new SqlConnection(builder.ConnectionString);
        }

        public override string Quote(string name) => "[" + name.Replace("]", "]]", StringComparison.Ordinal) + "]";

        public override string Literal(string value) => "N'" + value.Replace("'", "''", StringComparison.Ordinal) + "'";

        public override string Table(string space, string table)
        {
            var (schema, name) = Parts(table);
            return $"{Quote(space)}.{Quote(schema)}.{Quote(name)}";
        }

        public override string ShortName(string table) => table.StartsWith("dbo.", StringComparison.OrdinalIgnoreCase) ? table[4..] : table;

        public override string VersionLabel(string version) => "SQL Server " + (version.Split('.')[0] switch
        {
            "17" => "2025",
            "16" => "2022",
            "15" => "2019",
            "14" => "2017",
            "13" => "2016",
            "12" => "2014",
            "11" => "2012",
            _ => version,
        });

        public override string CurrentSpaceSql => "SELECT DB_NAME()";

        public override string? UseSql(string space) => "USE " + Quote(space);

        public override bool RollbackReads => true;

        public override string Begin => "BEGIN TRANSACTION";

        public override string Savepoint(string name) => "SAVE TRANSACTION " + name;

        public override string RollbackTo(string name) => "ROLLBACK TRANSACTION " + name;

        public override string SameValue(string column, string parameter) => $"({column} = {parameter} OR ({column} IS NULL AND {parameter} IS NULL))";

        public override string SelectTop(string table, int rows) => $"SELECT TOP {rows} * FROM {table}";

        /// <summary>Só com KeyInfo o servidor diz de que tabela vem cada coluna e qual é a chave.</summary>
        public override CommandBehavior Behavior(SqlStatement? statement) =>
            statement is { First: "SELECT" } && !statement.Words.Contains("INTO") ? CommandBehavior.KeyInfo : CommandBehavior.Default;

        public override string SpacesSql => "SELECT name FROM sys.databases WHERE HAS_DBACCESS(name) = 1 ORDER BY name";

        public override bool IsSystem(string space) => space is "master" or "tempdb" or "model" or "msdb";

        public override string TablesSql(string space)
        {
            var db = Quote(space);
            return $"SELECT s.name + '.' + o.name, CASE WHEN o.type = 'V' THEN 1 ELSE 0 END, (SELECT SUM(p.rows) FROM {db}.sys.partitions p WHERE p.object_id = o.object_id AND p.index_id IN (0, 1)), " +
                   $"(SELECT SUM(a.total_pages) * 8192 FROM {db}.sys.partitions p JOIN {db}.sys.allocation_units a ON a.container_id = p.partition_id WHERE p.object_id = o.object_id), '' " +
                   $"FROM {db}.sys.objects o JOIN {db}.sys.schemas s ON s.schema_id = o.schema_id WHERE o.type IN ('U', 'V') AND o.is_ms_shipped = 0 " +
                   "ORDER BY CASE WHEN s.name = 'dbo' THEN 0 ELSE 1 END, s.name, o.name";
        }

        public override string ColumnsSql(string space, string table)
        {
            var db = Quote(space);
            var (schema, name) = Parts(table);
            return "SELECT c.name, " + TypeName + ", CASE WHEN c.is_nullable = 1 THEN 'YES' ELSE 'NO' END, " +
                   $"CASE WHEN EXISTS (SELECT 1 FROM {db}.sys.indexes i JOIN {db}.sys.index_columns ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id WHERE i.is_primary_key = 1 AND ic.object_id = c.object_id AND ic.column_id = c.column_id) THEN 'PRI' ELSE '' END, " +
                   "dc.definition, CASE WHEN c.is_identity = 1 THEN 'identity' WHEN c.is_computed = 1 THEN 'computed' ELSE '' END, '' " +
                   $"FROM {db}.sys.columns c JOIN {db}.sys.types t ON t.user_type_id = c.user_type_id JOIN {db}.sys.objects o ON o.object_id = c.object_id JOIN {db}.sys.schemas s ON s.schema_id = o.schema_id " +
                   $"LEFT JOIN {db}.sys.default_constraints dc ON dc.object_id = c.default_object_id WHERE s.name = {Literal(schema)} AND o.name = {Literal(name)} ORDER BY c.column_id";
        }

        public override string IndexesSql(string space, string table)
        {
            var db = Quote(space);
            var (schema, name) = Parts(table);
            return "SELECT i.name, CASE WHEN i.is_unique = 1 THEN 0 ELSE 1 END, " +
                   $"STUFF((SELECT ', ' + c.name FROM {db}.sys.index_columns ic JOIN {db}.sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id WHERE ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.is_included_column = 0 ORDER BY ic.key_ordinal FOR XML PATH('')), 1, 2, '') " +
                   $"FROM {db}.sys.indexes i JOIN {db}.sys.objects o ON o.object_id = i.object_id JOIN {db}.sys.schemas s ON s.schema_id = o.schema_id WHERE s.name = {Literal(schema)} AND o.name = {Literal(name)} AND i.name IS NOT NULL ORDER BY i.name";
        }

        /// <summary>Só o banco atual: no SQL Server cada banco tem o seu catálogo. Tabela do dbo aparece sem o prefixo.</summary>
        public override string SchemaSql =>
            "SELECT DB_NAME(), CASE WHEN s.name = 'dbo' THEN o.name ELSE s.name + '.' + o.name END, c.name, " + TypeName + ", " +
            "CASE WHEN EXISTS (SELECT 1 FROM sys.indexes i JOIN sys.index_columns ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id WHERE i.is_primary_key = 1 AND ic.object_id = c.object_id AND ic.column_id = c.column_id) THEN 'PRI' ELSE '' END " +
            "FROM sys.columns c JOIN sys.types t ON t.user_type_id = c.user_type_id JOIN sys.objects o ON o.object_id = c.object_id JOIN sys.schemas s ON s.schema_id = o.schema_id " +
            "WHERE o.type IN ('U', 'V') AND o.is_ms_shipped = 0 ORDER BY s.name, o.name, c.column_id";

        public override (string Sql, int Column)? DefinitionSql(string space, string table, bool view) =>
            view ? ($"SELECT OBJECT_DEFINITION(OBJECT_ID({Literal(Table(space, table))}))", 0) : null;

        public override string? UsersSql =>
            "SELECT name, CASE type WHEN 'S' THEN 'login SQL' WHEN 'U' THEN 'usuário Windows' WHEN 'G' THEN 'grupo Windows' ELSE type_desc END + CASE WHEN is_disabled = 1 THEN ' · desativado' ELSE '' END " +
            "FROM sys.server_principals WHERE type IN ('S', 'U', 'G') AND name NOT LIKE '##%' ORDER BY name";

        public override string UserDetailSql(string name, string detail) =>
            "SELECT pr.name AS conta, pe.state_desc AS estado, pe.permission_name AS permissao, pe.class_desc AS sobre FROM sys.server_permissions pe JOIN sys.server_principals pr ON pr.principal_id = pe.grantee_principal_id " +
            $"WHERE pr.name = {Literal(name)} UNION ALL SELECT m.name, 'MEMBRO', r.name, 'SERVER_ROLE' FROM sys.server_role_members rm JOIN sys.server_principals r ON r.principal_id = rm.role_principal_id " +
            $"JOIN sys.server_principals m ON m.principal_id = rm.member_principal_id WHERE m.name = {Literal(name)}";

        public override bool Forbidden(DbException ex) => ex is SqlException { Number: 229 or 297 or 300 };

        public override IReadOnlyList<DbShortcut> Shortcuts { get; } =
        [
            new(false, "sessions", "Sessões", "quem está conectado e o que está rodando",
                "SELECT s.session_id AS sessao, s.login_name AS usuario, s.host_name AS maquina, s.program_name AS programa, DB_NAME(s.database_id) AS banco, s.status AS estado, r.command AS comando, r.wait_type AS esperando, r.blocking_session_id AS bloqueado_por, r.total_elapsed_time AS ms, t.text AS sql FROM sys.dm_exec_sessions s LEFT JOIN sys.dm_exec_requests r ON r.session_id = s.session_id OUTER APPLY sys.dm_exec_sql_text(r.sql_handle) t WHERE s.is_user_process = 1 ORDER BY s.session_id"),
            new(false, "lock", "Transações abertas", "transações em andamento e de qual sessão",
                "SELECT st.session_id AS sessao, s.login_name AS usuario, at.name AS nome, at.transaction_begin_time AS inicio, DATEDIFF(SECOND, at.transaction_begin_time, GETDATE()) AS segundos FROM sys.dm_tran_active_transactions at JOIN sys.dm_tran_session_transactions st ON st.transaction_id = at.transaction_id JOIN sys.dm_exec_sessions s ON s.session_id = st.session_id ORDER BY at.transaction_begin_time"),
            new(false, "size", "Tamanho dos bancos", "arquivos de dados e de log por banco",
                "SELECT DB_NAME(database_id) AS banco, CAST(SUM(CASE WHEN type = 0 THEN size ELSE 0 END) * 8 / 1024.0 AS decimal(18, 1)) AS dados_mb, CAST(SUM(CASE WHEN type = 1 THEN size ELSE 0 END) * 8 / 1024.0 AS decimal(18, 1)) AS log_mb, CAST(SUM(size) * 8 / 1024.0 AS decimal(18, 1)) AS total_mb FROM sys.master_files GROUP BY database_id ORDER BY SUM(size) DESC"),
            new(false, "table", "Maiores tabelas", "as 50 maiores tabelas do banco atual",
                "SELECT TOP 50 s.name AS esquema, o.name AS tabela, SUM(CASE WHEN p.index_id IN (0, 1) THEN p.rows ELSE 0 END) AS linhas, CAST(SUM(a.total_pages) * 8 / 1024.0 AS decimal(18, 1)) AS total_mb FROM sys.objects o JOIN sys.schemas s ON s.schema_id = o.schema_id JOIN sys.partitions p ON p.object_id = o.object_id JOIN sys.allocation_units a ON a.container_id = p.partition_id WHERE o.type = 'U' GROUP BY s.name, o.name ORDER BY SUM(a.total_pages) DESC"),
            new(false, "key", "Meus privilégios", "o que este usuário pode fazer no banco atual",
                "SELECT permission_name AS permissao, subentity_name AS detalhe FROM fn_my_permissions(NULL, 'DATABASE') ORDER BY permission_name"),
            new(false, "options", "Configuração do servidor", "opções em vigor",
                "SELECT name AS opcao, value_in_use AS valor, description AS descricao FROM sys.configurations ORDER BY name"),
            new(false, "gauge", "Consultas mais pesadas", "as 30 que mais gastaram CPU desde que o servidor subiu",
                "SELECT TOP 30 qs.execution_count AS execucoes, qs.total_worker_time / 1000 AS cpu_ms, qs.total_elapsed_time / 1000 AS tempo_ms, qs.total_logical_reads AS leituras, SUBSTRING(t.text, 1, 400) AS sql FROM sys.dm_exec_query_stats qs CROSS APPLY sys.dm_exec_sql_text(qs.sql_handle) t ORDER BY qs.total_worker_time DESC"),
            new(true, "info", "Versão", "versão e edição do servidor",
                "SELECT @@VERSION AS versao, SERVERPROPERTY('Edition') AS edicao, SERVERPROPERTY('ProductLevel') AS nivel, @@SERVERNAME AS servidor"),
            new(true, "sort", "Collations", "regras de ordenação disponíveis", "SELECT name AS collation, description AS descricao FROM fn_helpcollations() ORDER BY name"),
            new(true, "settings", "Arquivos dos bancos", "onde ficam os arquivos de dados e de log",
                "SELECT DB_NAME(database_id) AS banco, name AS nome, type_desc AS tipo, physical_name AS arquivo, CAST(size * 8 / 1024.0 AS decimal(18, 1)) AS mb FROM sys.master_files ORDER BY 1, type"),
        ];

        public override (string Space, string Table)? Source(System.Data.Common.DbColumn column, string? current)
        {
            if (string.IsNullOrEmpty(column.BaseTableName))
            {
                return null;
            }

            var space = string.IsNullOrEmpty(column.BaseCatalogName) ? current : column.BaseCatalogName;
            return space is null ? null : (space, (string.IsNullOrEmpty(column.BaseSchemaName) ? "dbo" : column.BaseSchemaName) + "." + column.BaseTableName);
        }

        public override string Describe(DbException ex) => ex is SqlException sql ? $"Erro {sql.Number}: {sql.Message}" : ex.Message;

        public override bool AccessDenied(DbException ex) => ex is SqlException { Number: 18456 or 18452 };

        public override bool Cancelled(DbException ex) => ex is SqlException { Number: 0, Class: 11 };

        public override string? ConnectHint(DbException ex, DbEndpoint endpoint) => (ex as SqlException)?.Number switch
        {
            4060 => $"O banco \"{endpoint.Database}\" não existe neste servidor (ou este usuário não tem acesso a ele).",
            -2 or -1 or 2 or 53 or 64 or 121 or 258 or 1225 or 1231 or 10053 or 10054 or 10060 or 10061 or 10065 or 11001 or 11004 => Unreachable(endpoint),
            _ => null,
        };

        public override string AssistantNotes =>
            "Dialeto SQL Server (T-SQL): nomes entre colchetes, SELECT TOP n (não existe LIMIT), GETDATE(), ISNULL, concatenação com +. As tabelas ficam em " +
            "banco.schema.tabela (o schema padrão é dbo). Não existe SHOW nem DESCRIBE: use read_file, sys.columns, sys.indexes ou INFORMATION_SCHEMA. " +
            "Comando de estrutura entra na transação. As consultas que você roda são desfeitas ao final (transação com ROLLBACK), então nada do que rodar grava.";

        private static (string Schema, string Name) Parts(string table)
        {
            var dot = table.IndexOf('.', StringComparison.Ordinal);
            return dot < 0 ? ("dbo", table) : (table[..dot], table[(dot + 1)..]);
        }
    }
}
