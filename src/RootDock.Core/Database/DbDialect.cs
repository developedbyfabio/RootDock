using System.Data;
using System.Data.Common;

namespace RootDock.Core.Database;

/// <summary>Os bancos que o RootDock fala.</summary>
[System.Text.Json.Serialization.JsonConverter(typeof(System.Text.Json.Serialization.JsonStringEnumConverter<DbEngine>))]
public enum DbEngine
{
    /// <summary>MySQL e MariaDB (mesmo protocolo).</summary>
    MySql,
    PostgreSql,
    SqlServer,

    /// <summary>Um arquivo local; não há servidor, usuário nem senha.</summary>
    Sqlite,
}

/// <summary>Um item pronto de administração ou de informações do sistema: uma consulta que se roda com dois cliques.</summary>
public sealed record DbShortcut(bool System, string Icon, string Name, string Detail, string Sql);

/// <summary>
/// O que muda de um banco para o outro: como conectar, como escrever nomes e textos, onde ficam as tabelas,
/// como é uma transação e o que o servidor responde quando recusa. O resto do programa não sabe qual banco é.
/// "Espaço" é o nível que agrupa as tabelas: banco no MySQL e no SQL Server, schema no PostgreSQL.
/// </summary>
public abstract partial class DbDialect
{
    private static readonly DbDialect[] All = [new MySqlDialect(), new PostgreSqlDialect(), new SqlServerDialect(), new SqliteDialect()];

    public static DbDialect For(DbEngine engine) => All[(int)engine];

    public abstract DbEngine Engine { get; }

    /// <summary>Nome para a pessoa ("PostgreSQL").</summary>
    public abstract string Name { get; }

    public abstract int DefaultPort { get; }

    /// <summary>Linguagem do editor (Monaco) com o realce mais próximo.</summary>
    public abstract string Language { get; }

    /// <summary>Como se chama o nível que agrupa as tabelas, no plural e no singular.</summary>
    public virtual string Spaces => "Bancos de dados";

    public virtual string Space => "banco";

    public abstract DbConnection Create(DbEndpoint endpoint, bool readOnly);

    /// <summary>Nome de tabela ou coluna do jeito seguro para este banco.</summary>
    public virtual string Quote(string name) => "\"" + name.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";

    /// <summary>Texto entre aspas simples para dentro de um comando.</summary>
    public virtual string Literal(string value) => "'" + value.Replace("'", "''", StringComparison.Ordinal) + "'";

    /// <summary>O nome completo da tabela dentro do espaço.</summary>
    public virtual string Table(string space, string table) => Quote(space) + "." + Quote(table);

    /// <summary>O nome da tabela como a pessoa escreve num comando quando já está no espaço dela.</summary>
    public virtual string ShortName(string table) => table;

    public virtual string VersionLabel(string version) => Name + " " + version.Split('-', ' ')[0];

    // ------------------------------------------------------------------ sessão e transação

    public abstract string CurrentSpaceSql { get; }

    /// <summary>O comando que troca o espaço atual, ou null se não dá para trocar.</summary>
    public abstract string? UseSql(string space);

    /// <summary>O comando mudou o espaço atual?</summary>
    public virtual bool ChangesSpace(SqlStatement statement) => statement.First == "USE";

    /// <summary>Comandos que deixam a conexão somente leitura e com limite de tempo. O primeiro tem de funcionar; os outros são tentados.</summary>
    public virtual IReadOnlyList<string> ReadOnlySetup => [];

    /// <summary>Sem modo somente leitura no servidor: cada consulta do assistente roda numa transação que é desfeita.</summary>
    public virtual bool RollbackReads => false;

    /// <summary>O servidor tem o seu próprio autocommit (MySQL); nos outros a transação manual é aberta pelo cliente.</summary>
    public virtual bool NativeAutocommit => false;

    /// <summary>Comando de estrutura grava tudo por conta própria (MySQL); nos outros ele entra na transação.</summary>
    public virtual bool DdlCommits => false;

    public virtual string Begin => "BEGIN";

    public virtual string Savepoint(string name) => "SAVEPOINT " + name;

    public virtual string RollbackTo(string name) => "ROLLBACK TO SAVEPOINT " + name;

    /// <summary>Igualdade que também vale para NULL (para conferir que a célula ainda tem o valor que estava na tela).</summary>
    public virtual string SameValue(string column, string parameter) => $"{column} IS NOT DISTINCT FROM {parameter}";

    /// <summary>Trava de "uma linha só" num UPDATE ou DELETE, onde o banco aceita.</summary>
    public virtual string OneRow => "";

    public virtual string SelectTop(string table, int rows) => $"SELECT * FROM {table} LIMIT {rows}";

    public virtual CommandBehavior Behavior(SqlStatement? statement) => CommandBehavior.Default;

    /// <summary>Liga os valores @p0, @p1... ao comando. Chegam como texto; o banco converte para o tipo da coluna.</summary>
    public virtual void Bind(DbCommand command, IReadOnlyList<string?> values)
    {
        for (var i = 0; i < values.Count; i++)
        {
            var parameter = command.CreateParameter();
            parameter.ParameterName = "@p" + i;
            parameter.Value = (object?)values[i] ?? DBNull.Value;
            command.Parameters.Add(parameter);
        }
    }

    // ------------------------------------------------------------------ estrutura

    public abstract string SpacesSql { get; }

    public abstract bool IsSystem(string space);

    /// <summary>Colunas: nome, é view (1/0), linhas aproximadas, bytes, comentário.</summary>
    public abstract string TablesSql(string space);

    /// <summary>Colunas: nome, tipo, YES/NO (aceita NULL), PRI se é da chave primária, padrão, extra, comentário.</summary>
    public abstract string ColumnsSql(string space, string table);

    /// <summary>Colunas: nome do índice, 0 se é único, colunas separadas por vírgula.</summary>
    public abstract string IndexesSql(string space, string table);

    /// <summary>Para o autocompletar. Colunas: espaço, tabela, coluna, tipo, PRI ou vazio.</summary>
    public abstract string SchemaSql { get; }

    /// <summary>O comando que devolve a definição (e em que coluna ela vem); null = o RootDock monta a partir das colunas.</summary>
    public virtual (string Sql, int Column)? DefinitionSql(string space, string table, bool view) => null;

    /// <summary>Contas do servidor (colunas: nome, detalhe), ou null se o banco não tem.</summary>
    public virtual string? UsersSql => null;

    public virtual string UserDetailSql(string name, string detail) => "";

    /// <summary>O erro quer dizer "sem permissão para listar"?</summary>
    public virtual bool Forbidden(DbException ex) => false;

    public abstract IReadOnlyList<DbShortcut> Shortcuts { get; }

    /// <summary>De que tabela vem a coluna de um resultado (para editar células); null = expressão.</summary>
    public virtual (string Space, string Table)? Source(System.Data.Common.DbColumn column, string? current) =>
        string.IsNullOrEmpty(column.BaseTableName) || string.IsNullOrEmpty(column.BaseSchemaName) ? null : (column.BaseSchemaName, column.BaseTableName);

    // ------------------------------------------------------------------ erros

    public abstract string Describe(DbException ex);

    public abstract bool AccessDenied(DbException ex);

    public abstract bool Cancelled(DbException ex);

    /// <summary>Erro de conexão explicado (servidor fora, banco inexistente...), ou null para usar <see cref="Describe"/>.</summary>
    public virtual string? ConnectHint(DbException ex, DbEndpoint endpoint) => null;

    /// <summary>O que o assistente precisa saber de diferente neste banco.</summary>
    public abstract string AssistantNotes { get; }

    protected static string Unreachable(DbEndpoint endpoint) =>
        $"Ninguém respondeu em {endpoint.Host}:{endpoint.Port}. Confira o endereço e a porta, se o banco aceita conexões de fora e se há firewall; se ele só aceita conexão local, use o túnel SSH.";
}
