namespace RootDock.Core.Database;

/// <summary>Um comando SQL dentro de um script: onde começa e termina, e as palavras soltas dele (fora de textos e comentários).</summary>
public sealed record SqlStatement(int Start, int End, string Text, IReadOnlyList<string> Words)
{
    public string First => Words.Count > 0 ? Words[0] : "";
}

public enum SqlKind
{
    /// <summary>Só lê (SELECT, SHOW, DESCRIBE, EXPLAIN).</summary>
    Read,

    /// <summary>Muda dados (INSERT, UPDATE, DELETE...).</summary>
    Write,

    /// <summary>Muda a estrutura ou permissões (CREATE, ALTER, DROP, GRANT...).</summary>
    Schema,

    /// <summary>Controle de transação (START TRANSACTION, COMMIT, ROLLBACK...).</summary>
    Transaction,

    /// <summary>Muda só a sessão (USE, SET).</summary>
    Session,

    Other,
}

/// <summary>Divide um script SQL em comandos e diz o que cada um faz, sem executar nada.</summary>
public static class SqlScript
{
    private static readonly HashSet<string> ReadWords = ["SELECT", "SHOW", "DESCRIBE", "DESC", "EXPLAIN", "WITH", "TABLE", "VALUES"];
    private static readonly HashSet<string> WriteWords = ["INSERT", "UPDATE", "DELETE", "REPLACE", "LOAD", "CALL", "DO", "HANDLER", "IMPORT", "MERGE", "EXEC", "EXECUTE", "COPY", "UPSERT"];
    private static readonly HashSet<string> SchemaWords = ["CREATE", "ALTER", "DROP", "TRUNCATE", "RENAME", "GRANT", "REVOKE", "OPTIMIZE", "REPAIR", "ANALYZE", "FLUSH", "INSTALL", "UNINSTALL", "KILL", "RESET", "PURGE", "VACUUM", "REINDEX", "COMMENT", "CLUSTER", "DBCC", "ATTACH", "DETACH", "DENY"];
    private static readonly HashSet<string> TransactionWords = ["START", "BEGIN", "COMMIT", "ROLLBACK", "SAVEPOINT", "RELEASE", "XA", "LOCK", "UNLOCK", "END", "ABORT", "SAVE"];
    private static readonly HashSet<string> NotReadOnly = ["INTO", "OUTFILE", "DUMPFILE", "LOAD_FILE", "SLEEP", "BENCHMARK", "GET_LOCK", "RELEASE_LOCK", "INSERT", "DELETE", "DROP", "ALTER", "TRUNCATE", "CREATE", "GRANT", "REVOKE", "CALL", "LOCK", "UPDATE", "MERGE", "EXEC", "EXECUTE", "COPY", "PG_SLEEP", "WAITFOR", "NEXTVAL", "SETVAL", "LO_IMPORT", "LO_EXPORT", "PG_READ_FILE", "PG_READ_BINARY_FILE", "DBLINK", "DBLINK_EXEC", "OPENROWSET", "OPENQUERY", "XP_CMDSHELL", "PG_TERMINATE_BACKEND", "PG_CANCEL_BACKEND", "LOAD_EXTENSION"];

    /// <summary>Os comandos do script, na ordem. Entende textos entre aspas, comentários e a linha DELIMITER.</summary>
    public static IReadOnlyList<SqlStatement> Split(string text) => Split(text, DbEngine.MySql);

    /// <summary>
    /// Idem, com as particularidades de cada banco: "#" só é comentário no MySQL (no SQL Server é tabela
    /// temporária e no PostgreSQL é operador); "$$ ... $$" é texto no PostgreSQL (corpo de função); uma linha
    /// só com GO separa lotes no SQL Server, onde [nome] é um identificador.
    /// </summary>
    public static IReadOnlyList<SqlStatement> Split(string text, DbEngine engine)
    {
        var result = new List<SqlStatement>();
        var words = new List<string>();
        var delimiter = ";";
        var start = -1;
        var end = 0;
        var i = 0;

        void Emit()
        {
            if (start >= 0)
            {
                result.Add(new SqlStatement(start, end, text[start..end], words.ToArray()));
            }

            words.Clear();
            start = -1;
        }

        void Mark(int from, int to)
        {
            if (start < 0)
            {
                start = from;
            }

            end = to;
        }

        while (i < text.Length)
        {
            var c = text[i];
            if (start < 0 && (c == 'd' || c == 'D') && AtLineStart(text, i) && Matches(text, i, "DELIMITER") && i + 9 < text.Length && text[i + 9] is ' ' or '\t')
            {
                // Comando do cliente, não do servidor: troca o separador (procedures e triggers usam "//" ou "$$").
                var lineEnd = text.IndexOf('\n', i);
                lineEnd = lineEnd < 0 ? text.Length : lineEnd;
                var value = text[(i + 10)..lineEnd].Trim();
                delimiter = value.Length > 0 ? value : ";";
                i = lineEnd;
                continue;
            }

            if (string.CompareOrdinal(text, i, delimiter, 0, delimiter.Length) == 0)
            {
                Emit();
                i += delimiter.Length;
                continue;
            }

            if (engine == DbEngine.SqlServer && (c == 'g' || c == 'G') && AtLineStart(text, i) && Matches(text, i, "GO") && OnlySpaceUntilLineEnd(text, i + 2))
            {
                Emit(); // separador de lotes do cliente: não vai para o servidor
                i += 2;
                continue;
            }

            if (engine == DbEngine.SqlServer && c == '[')
            {
                var close = text.IndexOf(']', i + 1);
                var to = close < 0 ? text.Length : close + 1;
                Mark(i, to);
                i = to;
                continue;
            }

            if (engine == DbEngine.PostgreSql && c == '$' && DollarTag(text, i) is { } tag)
            {
                var close = text.IndexOf(tag, i + tag.Length, StringComparison.Ordinal);
                var to = close < 0 ? text.Length : close + tag.Length;
                Mark(i, to);
                i = to;
                continue;
            }

            if (char.IsWhiteSpace(c))
            {
                i++;
            }
            else if ((c == '#' && engine == DbEngine.MySql) || (c == '-' && i + 1 < text.Length && text[i + 1] == '-' && (i + 2 >= text.Length || char.IsWhiteSpace(text[i + 2]) || char.IsControl(text[i + 2]))))
            {
                var lineEnd = text.IndexOf('\n', i);
                i = lineEnd < 0 ? text.Length : lineEnd;
            }
            else if (c == '/' && i + 1 < text.Length && text[i + 1] == '*')
            {
                var close = text.IndexOf("*/", i + 2, StringComparison.Ordinal);
                var to = close < 0 ? text.Length : close + 2;
                if (i + 2 < text.Length && text[i + 2] == '!')
                {
                    // Comentário executável do MySQL (/*! ... */): o servidor roda o que está dentro.
                    Mark(i, to);
                    words.Add("/*!");
                }

                i = to;
            }
            else if (c is '\'' or '"' or '`')
            {
                var j = i + 1;
                while (j < text.Length)
                {
                    if (text[j] == '\\' && c != '`' && j + 1 < text.Length)
                    {
                        j += 2;
                    }
                    else if (text[j] == c)
                    {
                        if (j + 1 < text.Length && text[j + 1] == c)
                        {
                            j += 2;
                        }
                        else
                        {
                            break;
                        }
                    }
                    else
                    {
                        j++;
                    }
                }

                var to = Math.Min(j + 1, text.Length);
                Mark(i, to);
                i = to;
            }
            else if (char.IsLetter(c) || c == '_')
            {
                var j = i + 1;
                while (j < text.Length && (char.IsLetterOrDigit(text[j]) || text[j] is '_' or '$'))
                {
                    j++;
                }

                words.Add(text[i..j].ToUpperInvariant());
                Mark(i, j);
                i = j;
            }
            else
            {
                Mark(i, i + 1);
                i++;
            }
        }

        Emit();
        return result;
    }

    private static bool OnlySpaceUntilLineEnd(string text, int from)
    {
        for (var i = from; i < text.Length && text[i] != '\n'; i++)
        {
            if (!char.IsWhiteSpace(text[i]))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>"$$" ou "$nome$" abrindo um texto do PostgreSQL; null se não for isso (ex.: o parâmetro $1).</summary>
    private static string? DollarTag(string text, int at)
    {
        var j = at + 1;
        while (j < text.Length && (char.IsLetter(text[j]) || text[j] == '_' || (j > at + 1 && char.IsDigit(text[j]))))
        {
            j++;
        }

        return j < text.Length && text[j] == '$' ? text[at..(j + 1)] : null;
    }

    /// <summary>O comando sob o cursor: aquele em que o cursor está, o que acabou na mesma linha, ou o próximo.</summary>
    public static SqlStatement? At(string text, int offset) => At(text, offset, DbEngine.MySql);

    public static SqlStatement? At(string text, int offset, DbEngine engine)
    {
        SqlStatement? previous = null;
        foreach (var statement in Split(text, engine))
        {
            if (offset < statement.Start)
            {
                var gapEnd = Math.Min(offset, text.Length);
                return previous is not null && text.AsSpan(previous.End, gapEnd - previous.End).IndexOf('\n') < 0 ? previous : statement;
            }

            if (offset <= statement.End)
            {
                return statement;
            }

            previous = statement;
        }

        return previous;
    }

    public static SqlKind Kind(SqlStatement statement)
    {
        var first = statement.First;
        if (first == "WITH")
        {
            return statement.Words.Any(w => w is "INSERT" or "UPDATE" or "DELETE" or "REPLACE") ? SqlKind.Write : SqlKind.Read;
        }

        if (first is "EXPLAIN" or "DESCRIBE" or "DESC")
        {
            return SqlKind.Read;
        }

        return ReadWords.Contains(first) ? SqlKind.Read
            : WriteWords.Contains(first) ? SqlKind.Write
            : SchemaWords.Contains(first) ? SqlKind.Schema
            : TransactionWords.Contains(first) ? SqlKind.Transaction
            : first is "USE" or "SET" ? SqlKind.Session
            : SqlKind.Other;
    }

    /// <summary>UPDATE ou DELETE sem WHERE: atinge a tabela inteira.</summary>
    public static bool MissingWhere(SqlStatement statement) =>
        statement.First is "UPDATE" or "DELETE" && !statement.Words.Contains("WHERE");

    /// <summary>O risco do comando, em palavras, ou null se não é dos que pedem confirmação.</summary>
    public static string? Risk(SqlStatement statement)
    {
        var words = statement.Words;
        return statement.First switch
        {
            "DROP" => "DROP apaga " + (words.Count > 1 ? Noun(words[1]) : "o objeto") + " de forma definitiva",
            "TRUNCATE" => "TRUNCATE apaga todas as linhas da tabela, sem volta nem com ROLLBACK",
            "DELETE" when MissingWhere(statement) => "DELETE sem WHERE apaga todas as linhas da tabela",
            "UPDATE" when MissingWhere(statement) => "UPDATE sem WHERE altera todas as linhas da tabela",
            "ALTER" when words.Contains("DROP") => "ALTER com DROP remove coluna, índice ou restrição de forma definitiva",
            _ => null,
        };
    }

    /// <summary>Comando que só lê, sem truques para escrever em arquivo ou segurar o servidor.</summary>
    public static bool IsReadOnly(SqlStatement statement) =>
        statement.First is "SHOW" or "DESCRIBE" or "DESC" // SHOW CREATE TABLE, SHOW GRANTS...: sempre leitura
        || (Kind(statement) == SqlKind.Read && !statement.Words.Any(NotReadOnly.Contains) && !(statement.Words.Contains("FOR") && statement.Words.Contains("UPDATE")));

    private static string Noun(string word) => word switch
    {
        "DATABASE" or "SCHEMA" => "o banco de dados inteiro",
        "TABLE" or "TEMPORARY" => "a tabela e os dados dela",
        "VIEW" => "a view",
        "INDEX" => "o índice",
        "USER" => "o usuário",
        _ => "o objeto",
    };

    private static bool AtLineStart(string text, int index)
    {
        for (var i = index - 1; i >= 0 && text[i] != '\n'; i--)
        {
            if (!char.IsWhiteSpace(text[i]))
            {
                return false;
            }
        }

        return true;
    }

    private static bool Matches(string text, int index, string word) =>
        index + word.Length <= text.Length && string.Compare(text, index, word, 0, word.Length, StringComparison.OrdinalIgnoreCase) == 0;
}
