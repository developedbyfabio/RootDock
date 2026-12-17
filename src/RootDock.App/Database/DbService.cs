using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Windows;
using DbException = System.Data.Common.DbException;
using Renci.SshNet;
using RootDock.App.Dialogs;
using RootDock.App.Rdp;
using RootDock.App.Remote;
using RootDock.App.Services;
using RootDock.App.Terminal;
using RootDock.Core.Database;
using RootDock.Core.Security;
using RootDock.Core.Sessions;

namespace RootDock.App.Database;

public enum DbTabState
{
    Connecting,
    Connected,
    Closed,
}

/// <summary>Uma aba de banco de dados aberta: a conexão da pessoa, a do assistente (somente leitura) e o túnel SSH, se houver.</summary>
public sealed class DbTab
{
    internal DbTab(string id, SessionEntry entry)
    {
        Id = id;
        Entry = entry;
    }

    public string Id { get; }

    public SessionEntry Entry { get; }

    public DbTabState State { get; internal set; } = DbTabState.Connecting;

    public DatabaseClient? Client { get; internal set; }

    /// <summary>O script que está no editor da aba (atualizado enquanto a pessoa digita).</summary>
    public string EditorText { get; internal set; } = "";

    /// <summary>Resumo do último comando rodado na aba (para o assistente "ler a tela").</summary>
    public string LastOutput { get; internal set; } = "";

    public string? User { get; internal set; }

    /// <summary>Bancos → tabelas → colunas [nome, tipo, chave], como foi lido da última vez (para o autocompletar e o assistente).</summary>
    internal Dictionary<string, Dictionary<string, List<string[]>>>? Schema { get; set; }

    /// <summary>O que este banco tem de diferente (nomes, transação, catálogo).</summary>
    public DbDialect Dialect => DbDialect.For(Entry.DatabaseEngine);

    internal DbEndpoint? Endpoint { get; set; }

    internal DatabaseClient? ReadOnlyClient { get; set; }

    internal ServerLink? Link { get; set; }

    internal ForwardedPortLocal? Forward { get; set; }

    internal CancellationTokenSource? Running { get; set; }

    internal Dictionary<string, TaskCompletionSource<bool>> Confirms { get; } = new();

    internal SemaphoreSlim ReadOnlyGate { get; } = new(1, 1);
}

/// <summary>
/// Abas de banco de dados (MySQL/MariaDB): conecta (direto ou por túnel SSH), roda os comandos pedidos pela página
/// e devolve resultados. As travas de segurança (comando sem WHERE, DROP, produção) ficam aqui, não na página.
/// </summary>
public sealed class DbService
{
    private const int DefaultLimit = 200;
    private readonly TerminalWorkspace _workspace;
    private readonly Window _owner;
    private readonly SessionManager _sessions;
    private readonly SessionLogins _logins;
    private readonly ServerLinkFactory _links;
    private readonly Action<string, bool> _notify;
    private readonly string _scripts;
    private readonly Dictionary<string, DbTab> _open = new();

    public DbService(TerminalWorkspace workspace, Window owner, CredentialVault vault, SessionManager sessions, ServerLinkFactory links, Action<string, bool> notify, string dataDirectory)
    {
        _workspace = workspace;
        _owner = owner;
        _sessions = sessions;
        _logins = new SessionLogins(vault);
        _links = links;
        _notify = notify;
        _scripts = Path.Combine(dataDirectory, "sql");
    }

    /// <summary>Uma aba conectou, fechou, trocou de banco ou teve a estrutura alterada.</summary>
    public event Action<DbTab>? Changed;

    public IEnumerable<SessionEntry> OpenEntries => _open.Values.Select(t => t.Entry);

    public int OpenCount => _open.Count;

    /// <summary>As abas de banco abertas.</summary>
    public IEnumerable<DbTab> Tabs => _open.Values;

    public int ConnectedCount => _open.Values.Count(t => t.State == DbTabState.Connected);

    public DbTab? Find(string? paneId) => paneId is not null && _open.TryGetValue(paneId, out var tab) ? tab : null;

    public void Open(SessionEntry entry)
    {
        var tab = new DbTab(Guid.NewGuid().ToString("N"), entry);
        _open[tab.Id] = tab;
        _sessions.Touch(entry);
        tab.EditorText = ReadScript(entry);
        _workspace.NotifySessionsChanged();
        _workspace.Send(new
        {
            type = "openDb",
            id = tab.Id,
            title = entry.Name,
            env = entry.Environment.ToString(),
            host = entry.DatabaseEngine == DbEngine.Sqlite ? Path.GetFileName(entry.Host)
                : entry.Port == tab.Dialect.DefaultPort ? entry.Host : $"{entry.Host}:{entry.Port}",
            script = tab.EditorText,
            limit = DefaultLimit,
            engine = entry.DatabaseEngine.ToString(),
            language = tab.Dialect.Language,
            product = tab.Dialect.Name,
            space = tab.Dialect.Space,
        });
        _workspace.FocusTerminal();
        _ = ConnectAsync(tab, null);
    }

    /// <summary>Põe um comando no editor da aba (no fim do script) e, se pedido, roda.</summary>
    public void Insert(DbTab tab, string sql, bool run) => _workspace.Send(new { type = "dbInsert", id = tab.Id, text = sql, run });

    /// <summary>Troca o banco (ou schema) em uso na aba, sem escrever nada no script nem na saída.</summary>
    public void Use(DbTab tab, string space) => _ = UseAsync(tab, space);

    /// <summary>Roda na aba e mostra o resultado na grade, sem mexer no script do editor (itens da árvore: sessões, variáveis...).</summary>
    public void Show(DbTab tab, string sql) => _ = RunAsync(tab, sql, -1, DefaultLimit, detached: true);

    /// <summary>
    /// Põe na grade da aba um resultado que já foi buscado por fora (a consulta do assistente, feita na
    /// conexão somente leitura). Se a aba estiver rodando algo, não interrompe: só não mostra.
    /// </summary>
    public void Present(DbTab tab, SqlStatement statement, DbResult result)
    {
        if (tab.State != DbTabState.Connected || tab.Running is not null)
        {
            return;
        }

        var run = Guid.NewGuid().ToString("N");
        _workspace.Send(new { type = "dbBusy", id = tab.Id, busy = true, run, count = 1, detached = true, source = "assistente" });
        Result(tab, run, 0, statement, result, null, new StringBuilder());
        _workspace.Send(new { type = "dbBusy", id = tab.Id, busy = false, run });
    }

    /// <summary>Conexão somente leitura da aba (a do assistente): o servidor recusa qualquer escrita nela.</summary>
    public async Task<DatabaseClient> ReadOnlyAsync(DbTab tab, CancellationToken ct)
    {
        await tab.ReadOnlyGate.WaitAsync(ct);
        try
        {
            if (tab.ReadOnlyClient is { IsOpen: true } ready)
            {
                return ready;
            }

            if (tab.Endpoint is null || tab.State != DbTabState.Connected)
            {
                throw new IOException("A aba do banco não está conectada.");
            }

            if (tab.ReadOnlyClient is { } stale)
            {
                await stale.DisposeAsync();
            }

            // Onde o espaço é o próprio banco (MySQL, SQL Server), a conexão de leitura já abre no banco em que a aba está.
            var same = tab.Entry.DatabaseEngine is DbEngine.MySql or DbEngine.SqlServer;
            var client = new DatabaseClient(same ? tab.Endpoint with { Database = tab.Client?.CurrentDatabase ?? tab.Endpoint.Database } : tab.Endpoint, readOnly: true);
            await client.OpenAsync(ct);
            if (!same && tab.Client?.CurrentDatabase is { } space && space != client.CurrentDatabase && tab.Dialect.UseSql(space) is { } use)
            {
                await client.RunAsync(use, 1, ct); // PostgreSQL: mesmo schema da aba
            }

            tab.ReadOnlyClient = client;
            return client;
        }
        finally
        {
            tab.ReadOnlyGate.Release();
        }
    }

    /// <summary>Mensagens da página para as abas de banco. true = era de banco.</summary>
    public bool Handle(string type, string? id, JsonElement msg)
    {
        if (!type.StartsWith("db", StringComparison.Ordinal) || type.Length < 3 || !char.IsUpper(type[2]))
        {
            return false;
        }

        if (id is null || !_open.TryGetValue(id, out var tab))
        {
            return true;
        }

        switch (type)
        {
            case "dbRun":
                _ = RunAsync(tab, Text(msg, "text"), msg.TryGetProperty("offset", out var offset) ? offset.GetInt32() : -1,
                    msg.TryGetProperty("limit", out var limit) ? Math.Clamp(limit.GetInt32(), 1, 100_000) : DefaultLimit);
                break;
            case "dbCancel":
                tab.Running?.Cancel();
                tab.Client?.Cancel();
                break;
            case "dbUse":
                Use(tab, Text(msg, "name"));
                break;
            case "dbSpaces":
                _ = PostSpacesAsync(tab);
                break;
            case "dbCommit":
                _ = EndTransactionAsync(tab, commit: true);
                break;
            case "dbRollback":
                _ = EndTransactionAsync(tab, commit: false);
                break;
            case "dbMode":
                _ = SetModeAsync(tab, msg.GetProperty("manual").GetBoolean());
                break;
            case "dbConfirmAnswer":
                if (tab.Confirms.Remove(Text(msg, "token"), out var answer))
                {
                    answer.TrySetResult(msg.GetProperty("ok").GetBoolean());
                }

                break;
            case "dbScript":
                tab.EditorText = Text(msg, "text");
                SaveScript(tab.Entry, tab.EditorText);
                break;
            case "dbEdit":
                _ = EditAsync(tab, msg.Clone()); // a mensagem original é descartada assim que este método retorna
                break;
            case "dbReconnect":
                if (tab.State != DbTabState.Connecting)
                {
                    _ = ConnectAsync(tab, null);
                }

                break;
            case "dbExport":
                Export(Text(msg, "name"), Text(msg, "text"));
                break;
            case "dbClosed":
                _open.Remove(id);
                foreach (var pending in tab.Confirms.Values)
                {
                    pending.TrySetResult(false);
                }

                _ = DisconnectAsync(tab);
                tab.State = DbTabState.Closed;
                _workspace.NotifySessionsChanged();
                Changed?.Invoke(tab);
                break;
        }

        return true;
    }

    public void CloseAll()
    {
        foreach (var tab in _open.Values.ToList())
        {
            tab.State = DbTabState.Closed;
            _ = DisconnectAsync(tab);
        }

        _open.Clear();
    }

    // ------------------------------------------------------------------ conexão

    private async Task ConnectAsync(DbTab tab, string? message)
    {
        await DisconnectAsync(tab);
        tab.State = DbTabState.Connecting;
        PostState(tab, "Conectando...");
        Changed?.Invoke(tab);
        while (true)
        {
            // SQLite é um arquivo (não há login); SQL Server sem usuário entra com a conta do Windows.
            var engine = tab.Entry.DatabaseEngine;
            var noLogin = engine == DbEngine.Sqlite || (engine == DbEngine.SqlServer && string.IsNullOrWhiteSpace(tab.Entry.Username) && tab.Entry.Logins.Count == 0);
            var credentials = noLogin ? new RdpCredentials("", "", Remember: false) : Login(tab.Entry, message);
            if (credentials is null)
            {
                Fail(tab, "Conexão cancelada.");
                return;
            }

            try
            {
                var host = tab.Entry.Host;
                var port = tab.Entry.Port;
                if (engine != DbEngine.Sqlite && tab.Entry.JumpSessionId is { } jumpId)
                {
                    var jump = _sessions.Document.Sessions.FirstOrDefault(s => s.Id == jumpId)
                               ?? throw new IOException("A sessão SSH usada como túnel não existe mais. Edite a sessão do banco e escolha outra.");
                    PostState(tab, $"Abrindo o túnel SSH por {jump.Name}...");
                    tab.Link ??= await _links.ConnectAsync(jump, CancellationToken.None);
                    var ssh = await tab.Link.GetCommandsAsync(CancellationToken.None);
                    if (tab.Forward is null)
                    {
                        var forward = new ForwardedPortLocal(IPAddress.Loopback.ToString(), (uint)FreePort(), host, (uint)port);
                        ssh.AddForwardedPort(forward);
                        forward.Start();
                        tab.Forward = forward;
                    }

                    host = tab.Forward.BoundHost;
                    port = (int)tab.Forward.BoundPort;
                    PostState(tab, "Conectando ao banco pelo túnel...");
                }

                var endpoint = new DbEndpoint(host, port, credentials.Username, credentials.Password ?? "", tab.Entry.Database) { Engine = engine };
                var client = new DatabaseClient(endpoint);
                try
                {
                    await client.OpenAsync(CancellationToken.None);
                }
                catch
                {
                    await client.DisposeAsync();
                    throw;
                }

                if (!_open.ContainsKey(tab.Id))
                {
                    await client.DisposeAsync(); // a aba foi fechada enquanto conectava
                    return;
                }

                await RestoreSpaceAsync(tab, client);
                tab.Client = client;
                tab.Endpoint = endpoint;
                tab.User = credentials.Username.Length > 0 ? credentials.Username : engine == DbEngine.Sqlite ? "arquivo" : Environment.UserName;
                if (tab.Entry.Environment == SessionEnvironment.Production)
                {
                    // Produção abre em transação manual: nada é gravado de vez sem um COMMIT.
                    await client.SetManualCommitAsync(true, CancellationToken.None);
                }

                if (!noLogin)
                {
                    Remember(tab.Entry, credentials);
                }

                tab.State = DbTabState.Connected;
                _workspace.NotifySessionsChanged();
                PostState(tab, null);
                Changed?.Invoke(tab);
                _ = PostSchemaAsync(tab);
                return;
            }
            catch (DbException ex) when (!noLogin && tab.Dialect.AccessDenied(ex))
            {
                message = "Usuário ou senha recusados pelo banco. Confira e tente de novo.";
                PostState(tab, message);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Log.Error("Banco: conectar", ex);
                var target = new DbEndpoint(tab.Entry.Host, tab.Entry.Port, credentials.Username, "", tab.Entry.Database) { Engine = engine };
                Fail(tab, "Não foi possível conectar: " + (ex is DbException db ? tab.Dialect.ConnectHint(db, target) ?? tab.Dialect.Describe(db) : Describe(ex)));
                return;
            }
        }
    }

    /// <summary>
    /// Testa uma sessão de banco ainda não salva (o botão "Testar conexão" do editor de sessões): abre o túnel,
    /// se houver, conecta, lê versão e bancos, e fecha tudo. Não guarda nada.
    /// </summary>
    public async Task<string> TestAsync(SessionEntry entry, string user, string password, CancellationToken ct)
    {
        ServerLink? link = null;
        ForwardedPortLocal? forward = null;
        try
        {
            var (host, port) = (entry.Host, entry.Port);
            if (entry.DatabaseEngine != DbEngine.Sqlite && entry.JumpSessionId is { } jumpId)
            {
                var jump = _sessions.Document.Sessions.FirstOrDefault(s => s.Id == jumpId)
                           ?? throw new IOException("A sessão SSH escolhida como túnel não existe mais.");
                try
                {
                    link = await _links.ConnectAsync(jump, ct);
                    var ssh = await link.GetCommandsAsync(ct);
                    forward = new ForwardedPortLocal(IPAddress.Loopback.ToString(), (uint)FreePort(), host, (uint)port);
                    ssh.AddForwardedPort(forward);
                    forward.Start();
                }
                catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
                {
                    throw new IOException($"O túnel SSH por \"{jump.Name}\" não abriu: {Describe(ex)}", ex);
                }

                (host, port) = (forward.BoundHost, (int)forward.BoundPort);
            }

            var dialect = DbDialect.For(entry.DatabaseEngine);
            var target = new DbEndpoint(entry.Host, entry.Port, user, "", entry.Database) { Engine = entry.DatabaseEngine };
            await using var client = new DatabaseClient(new DbEndpoint(host, port, user, password, entry.Database) { Engine = entry.DatabaseEngine });
            try
            {
                await client.OpenAsync(ct);
            }
            catch (DbException ex)
            {
                throw new IOException(dialect.AccessDenied(ex) ? "O banco recusou o usuário ou a senha." : dialect.ConnectHint(ex, target) ?? dialect.Describe(ex), ex);
            }

            var spaces = (await client.DatabasesAsync(ct)).Count(name => !dialect.IsSystem(name));
            return client.Product
                   + (forward is null ? "" : " pelo túnel SSH")
                   + (entry.DatabaseEngine == DbEngine.Sqlite ? "" : $" · {spaces} {dialect.Space}(s) visível(is)" + (user.Length > 0 ? " para " + user : ""))
                   + (client.CurrentDatabase is { } current && entry.DatabaseEngine != DbEngine.Sqlite ? $" · {dialect.Space} {current} selecionado" : "") + ".";
        }
        finally
        {
            try
            {
                forward?.Stop();
                forward?.Dispose();
            }
            catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or Renci.SshNet.Common.SshException)
            {
                // o servidor SSH já tinha caído
            }

            link?.Dispose();
        }
    }

    private void Fail(DbTab tab, string message)
    {
        tab.State = DbTabState.Closed;
        _workspace.NotifySessionsChanged();
        PostState(tab, message);
        Changed?.Invoke(tab);
    }

    private static async Task DisconnectAsync(DbTab tab)
    {
        tab.Running?.Cancel();
        var clients = new[] { tab.Client, tab.ReadOnlyClient };
        tab.Client = null;
        tab.ReadOnlyClient = null;
        foreach (var client in clients)
        {
            if (client is not null)
            {
                await client.DisposeAsync();
            }
        }

        if (tab.State == DbTabState.Closed)
        {
            // Aba fechada de vez: o túnel vai junto. Numa reconexão ele é reaproveitado.
            try
            {
                tab.Forward?.Stop();
                tab.Forward?.Dispose();
            }
            catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or Renci.SshNet.Common.SshException)
            {
                // o servidor SSH já tinha caído
            }

            tab.Forward = null;
            tab.Link?.Dispose();
            tab.Link = null;
        }
    }

    private RdpCredentials? Login(SessionEntry entry, string? message)
    {
        string? Password(string user)
        {
            try
            {
                return _logins.ReadPassword(entry, user);
            }
            catch (Exception ex)
            {
                Log.Error("Banco: ler senha", ex);
                return null;
            }
        }

        IReadOnlyList<SavedLogin> saved;
        try
        {
            saved = _logins.List(entry);
        }
        catch (Exception ex)
        {
            Log.Error("Banco: listar logins", ex);
            saved = [];
        }

        var ask = message is not null || saved.Count == 0 || (entry.ChooseLoginOnConnect && saved.Count > 1);
        if (!ask && saved.FirstOrDefault(s => s.IsDefault) is { HasPassword: true } login && Password(login.Username) is { } stored)
        {
            return new RdpCredentials(login.Username, stored, Remember: false);
        }

        return RdpLoginWindow.Ask(_owner, entry, saved, Password, message);
    }

    private void Remember(SessionEntry entry, RdpCredentials credentials)
    {
        var target = _sessions.Document.Sessions.FirstOrDefault(s => s.Id == entry.Id);
        if (target is null || (target.Logins.Contains(credentials.Username, StringComparer.Ordinal) && !credentials.Remember))
        {
            return;
        }

        try
        {
            _logins.Save(target, credentials.Username, credentials.Remember ? credentials.Password : null);
            _sessions.Save();
        }
        catch (Exception ex)
        {
            Log.Error("Banco: salvar login", ex);
        }
    }

    // ------------------------------------------------------------------ comandos

    private async Task RunAsync(DbTab tab, string text, int offset, int limit, bool detached = false)
    {
        if (tab.Client is not { } client || tab.State != DbTabState.Connected || tab.Running is not null)
        {
            return;
        }

        IReadOnlyList<SqlStatement> statements = offset >= 0
            ? SqlScript.At(text, offset, client.Engine) is { } one ? [one] : []
            : SqlScript.Split(text, client.Engine);
        if (statements.Count == 0)
        {
            return;
        }

        using var running = new CancellationTokenSource();
        tab.Running = running;
        var run = Guid.NewGuid().ToString("N");
        var log = new StringBuilder();
        var refresh = false;
        _workspace.Send(new { type = "dbBusy", id = tab.Id, busy = true, run, count = statements.Count, detached });
        try
        {
            for (var i = 0; i < statements.Count; i++)
            {
                var statement = statements[i];
                var kind = SqlScript.Kind(statement);
                var risk = SqlScript.Risk(statement)
                           ?? (tab.Entry.Environment == SessionEnvironment.Production && !client.ManualCommit && kind is SqlKind.Write or SqlKind.Schema
                               ? "Banco de PRODUÇÃO em modo Auto: o comando grava na hora, sem ROLLBACK"
                               : null);
                if (risk is not null && !await ConfirmAsync(tab, statement.Text, risk))
                {
                    Result(tab, run, i, statement, null, "Cancelado: o comando não foi executado.", log);
                    break;
                }

                try
                {
                    var result = await client.RunAsync(statement.Text, limit, running.Token);
                    refresh |= kind == SqlKind.Schema || client.Dialect.ChangesSpace(statement);
                    Result(tab, run, i, statement, result, null, log);
                }
                catch (OperationCanceledException)
                {
                    Result(tab, run, i, statement, null, "Interrompido.", log);
                    break;
                }
                catch (DbException ex)
                {
                    Result(tab, run, i, statement, null, client.Dialect.Describe(ex), log);
                    break; // como no DBeaver: o script para no primeiro erro
                }
                catch (Exception ex) when (ex is IOException or SocketException or InvalidOperationException or ObjectDisposedException)
                {
                    Result(tab, run, i, statement, null, "A conexão com o banco caiu: " + Describe(ex), log);
                    break;
                }
            }
        }
        finally
        {
            tab.Running = null;
            tab.LastOutput = log.ToString();
            _workspace.Send(new { type = "dbBusy", id = tab.Id, busy = false, run });
            if (!client.IsOpen && tab.State == DbTabState.Connected)
            {
                Fail(tab, "A conexão com o banco caiu.");
            }
            else
            {
                PostState(tab, null);
                if (refresh)
                {
                    RememberSpace(tab);
                    Changed?.Invoke(tab);
                    _ = PostSchemaAsync(tab);
                }
            }
        }
    }

    private async Task UseAsync(DbTab tab, string space)
    {
        if (space.Length == 0 || tab.Client is not { } client || tab.State != DbTabState.Connected || client.CurrentDatabase == space
            || tab.Dialect.UseSql(space) is not { } use)
        {
            return;
        }

        if (tab.Running is not null)
        {
            _notify($"Espere o comando em andamento terminar para trocar de {tab.Dialect.Space}.", true);
            return;
        }

        using var running = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        tab.Running = running; // nada mais roda na aba no meio da troca
        try
        {
            await client.RunAsync(use, 1, running.Token);
        }
        catch (DbException ex)
        {
            _notify($"Não foi possível usar o {tab.Dialect.Space} \"{space}\": {client.Dialect.Describe(ex)}", true);
        }
        catch (OperationCanceledException)
        {
            _notify($"O banco demorou demais para trocar de {tab.Dialect.Space}.", true);
        }
        catch (Exception ex) when (ex is IOException or SocketException or InvalidOperationException or ObjectDisposedException)
        {
            // a conexão caiu: tratado logo abaixo
        }
        finally
        {
            tab.Running = null;
        }

        if (!client.IsOpen && tab.State == DbTabState.Connected)
        {
            Fail(tab, "A conexão com o banco caiu.");
            return;
        }

        RememberSpace(tab);
        PostState(tab, null);
        Changed?.Invoke(tab);
    }

    private void Result(DbTab tab, string run, int index, SqlStatement statement, DbResult? result, string? error, StringBuilder log)
    {
        log.Append("> ").AppendLine(statement.Text.Length > 2000 ? statement.Text[..2000] + "…" : statement.Text);
        if (error is not null)
        {
            log.AppendLine(error);
        }
        else if (result!.HasRows)
        {
            log.AppendLine($"{result.Rows.Count} linha(s){(result.Truncated ? " (há mais)" : "")}; colunas: {string.Join(", ", result.Columns.Select(c => c.Name))}");
            foreach (var row in result.Rows.Take(30))
            {
                log.AppendLine(string.Join(" | ", row.Select(v => v is null ? "NULL" : v.Length > 80 ? v[..80] + "…" : v)));
            }
        }
        else
        {
            log.AppendLine($"{result.Affected} linha(s) afetada(s)");
        }

        _workspace.Send(new
        {
            type = "dbResult",
            id = tab.Id,
            run,
            index,
            sql = statement.Text,
            start = statement.Start,
            end = statement.End,
            error,
            columns = result?.Columns.Select(c => new { name = c.Name, type = c.Type }),
            rows = result?.Rows,
            truncated = result?.Truncated ?? false,
            affected = result?.Affected ?? 0,
            ms = (long)(result?.Elapsed.TotalMilliseconds ?? 0),
            kind = SqlScript.Kind(statement).ToString(),
            edit = result?.Source is { } source
                ? new { database = source.Database, table = source.Table, columns = source.BaseColumns, keys = source.KeyColumns }
                : null,
        });
    }

    private Task<bool> ConfirmAsync(DbTab tab, string sql, string reason)
    {
        var token = Guid.NewGuid().ToString("N");
        var answer = new TaskCompletionSource<bool>();
        tab.Confirms[token] = answer;
        _workspace.Send(new
        {
            type = "dbConfirm",
            id = tab.Id,
            token,
            sql,
            reason,
            production = tab.Entry.Environment == SessionEnvironment.Production,
        });
        return answer.Task;
    }

    /// <summary>
    /// Grava as células editadas na grade: um UPDATE por célula, achando a linha pela chave primária inteira e
    /// conferindo que o valor ainda é o que estava na tela. Ou todas entram, ou nenhuma.
    /// </summary>
    private async Task EditAsync(DbTab tab, JsonElement msg)
    {
        var token = Text(msg, "token");
        var refresh = false;
        void Reply(bool ok, string message) => _workspace.Send(new { type = "dbEdited", id = tab.Id, token, ok, message, refresh = ok && refresh });
        if (tab.Client is not { } client || tab.State != DbTabState.Connected || tab.Running is not null)
        {
            Reply(false, "A aba está ocupada ou desconectada.");
            return;
        }

        var database = Text(msg, "database");
        var table = Text(msg, "table");
        var dialect = client.Dialect;
        var name = dialect.Table(database, table);
        const string Mark = "rootdock_edicao";
        using var running = new CancellationTokenSource();
        tab.Running = running;
        var manual = client.ManualCommit;
        var started = false;
        try
        {
            var columns = await client.ColumnsAsync(database, table, running.Token);
            var primary = columns.Where(c => c.Key == "PRI").Select(c => c.Name).ToList();
            if (primary.Count == 0)
            {
                Reply(false, $"A tabela {table} não tem chave primária: sem ela não dá para saber qual linha alterar. Use um UPDATE no editor.");
                return;
            }

            var commands = new List<(string Sql, List<string?> Values)>();
            foreach (var change in msg.GetProperty("changes").EnumerateArray())
            {
                var column = Text(change, "column");
                if (!columns.Any(c => c.Name == column))
                {
                    Reply(false, $"A coluna {column} não existe mais na tabela {table}.");
                    return;
                }

                var values = new List<string?> { Nullable(change, "value") };
                var where = new List<string>();
                foreach (var key in primary)
                {
                    if (!change.GetProperty("keys").TryGetProperty(key, out var keyValue) || keyValue.ValueKind != JsonValueKind.String)
                    {
                        Reply(false, $"O resultado não traz a chave primária inteira ({string.Join(", ", primary)}): inclua essas colunas no SELECT para poder editar.");
                        return;
                    }

                    where.Add($"{dialect.Quote(key)} = @p{values.Count}");
                    values.Add(keyValue.GetString());
                }

                // O valor que estava na tela entra no WHERE: se alguém mudou a linha nesse meio tempo, nada é sobrescrito.
                if (!primary.Contains(column))
                {
                    where.Add(dialect.SameValue(dialect.Quote(column), "@p" + values.Count));
                    values.Add(Nullable(change, "old"));
                }

                commands.Add(($"UPDATE {name} SET {dialect.Quote(column)} = @p0 WHERE {string.Join(" AND ", where)}{dialect.OneRow}", values));
            }

            // Linhas novas: só as colunas preenchidas entram no INSERT; o resto fica com o padrão da tabela.
            var inserted = 0;
            if (msg.TryGetProperty("inserts", out var inserts))
            {
                foreach (var row in inserts.EnumerateArray())
                {
                    var names = new List<string>();
                    var values = new List<string?>();
                    foreach (var field in row.EnumerateObject())
                    {
                        if (!columns.Any(c => c.Name == field.Name))
                        {
                            Reply(false, $"A coluna {field.Name} não existe mais na tabela {table}.");
                            return;
                        }

                        names.Add(dialect.Quote(field.Name));
                        values.Add(field.Value.ValueKind == JsonValueKind.String ? field.Value.GetString() : null);
                    }

                    commands.Add(($"INSERT INTO {name} ({string.Join(", ", names)}) VALUES ({string.Join(", ", values.Select((_, i) => "@p" + i))})", values));
                    inserted++;
                }
            }

            // Linhas excluídas: sempre pela chave primária inteira, uma linha por comando.
            var deleted = 0;
            if (msg.TryGetProperty("deletes", out var deletes))
            {
                foreach (var row in deletes.EnumerateArray())
                {
                    var values = new List<string?>();
                    var where = new List<string>();
                    foreach (var key in primary)
                    {
                        if (!row.TryGetProperty(key, out var keyValue) || keyValue.ValueKind != JsonValueKind.String)
                        {
                            Reply(false, $"O resultado não traz a chave primária inteira ({string.Join(", ", primary)}): inclua essas colunas no SELECT para poder excluir.");
                            return;
                        }

                        where.Add($"{dialect.Quote(key)} = @p{values.Count}");
                        values.Add(keyValue.GetString());
                    }

                    commands.Add(($"DELETE FROM {name} WHERE {string.Join(" AND ", where)}{dialect.OneRow}", values));
                    deleted++;
                }
            }

            if (commands.Count == 0)
            {
                Reply(true, "");
                return;
            }

            refresh = inserted + deleted > 0;
            var production = tab.Entry.Environment == SessionEnvironment.Production;
            var what = string.Join(", ", new[]
            {
                commands.Count - inserted - deleted is > 0 and var cells ? $"alterar {cells} célula(s)" : null,
                inserted > 0 ? $"incluir {inserted} linha(s)" : null,
                deleted > 0 ? $"EXCLUIR {deleted} linha(s)" : null,
            }.Where(part => part is not null));
            if ((production || deleted > 0)
                && !await ConfirmAsync(tab, string.Join(";\n", commands.Select(c => Preview(dialect, c.Sql, c.Values))), $"Gravar em {table}: {what}" + (production ? ", num banco de PRODUÇÃO" : "")))
            {
                Reply(false, "");
                return;
            }

            await client.EnsureTransactionAsync(running.Token);
            await client.ExecuteAsync(manual ? dialect.Savepoint(Mark) : dialect.Begin, [], running.Token);
            started = true;
            foreach (var (sql, values) in commands)
            {
                if (await client.ExecuteAsync(sql, values, running.Token) != 1)
                {
                    await client.ExecuteAsync(manual ? dialect.RollbackTo(Mark) : "ROLLBACK", [], CancellationToken.None);
                    Reply(false, "Nada foi gravado: uma das linhas mudou no banco depois da consulta (ou não existe mais). Rode a consulta de novo e refaça a edição.");
                    refresh = false;
                    return;
                }
            }

            if (!manual)
            {
                await client.ExecuteAsync("COMMIT", [], CancellationToken.None);
            }

            client.AddPending(commands.Count);
            tab.LastOutput = string.Join("\n", commands.Select(c => "> " + Preview(dialect, c.Sql, c.Values))) + "\n1 linha afetada em cada comando";
            Reply(true, manual
                ? $"{commands.Count} alteração(ões) feita(s) na transação: falta o Commit para gravar de vez."
                : $"{commands.Count} alteração(ões) gravada(s) em {table}.");
        }
        catch (Exception ex) when (ex is DbException or IOException or SocketException or InvalidOperationException or OperationCanceledException)
        {
            if (started)
            {
                try
                {
                    await client.ExecuteAsync(manual ? dialect.RollbackTo(Mark) : "ROLLBACK", [], CancellationToken.None);
                }
                catch (Exception inner) when (inner is DbException or IOException or SocketException or InvalidOperationException)
                {
                    // a conexão caiu: o servidor já desfez a transação
                }
            }

            Reply(false, "Nada foi gravado: " + (ex is DbException failure ? dialect.Describe(failure) : Describe(ex)));
        }
        finally
        {
            tab.Running = null;
            PostState(tab, null);
        }
    }

    private static string? Nullable(JsonElement item, string name) =>
        item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    /// <summary>O comando com os valores no lugar, só para mostrar à pessoa (o que roda usa valores à parte).</summary>
    private static string Preview(DbDialect dialect, string sql, IReadOnlyList<string?> values)
    {
        for (var i = values.Count - 1; i >= 0; i--)
        {
            sql = sql.Replace("@p" + i, values[i] is { } value ? dialect.Literal(value) : "NULL", StringComparison.Ordinal);
        }

        return sql;
    }

    private async Task EndTransactionAsync(DbTab tab, bool commit)
    {
        if (tab.Client is not { } client || tab.Running is not null)
        {
            return;
        }

        try
        {
            if (commit)
            {
                await client.CommitAsync(CancellationToken.None);
            }
            else
            {
                await client.RollbackAsync(CancellationToken.None);
            }

            _notify(commit ? "COMMIT feito: as alterações foram gravadas." : "ROLLBACK feito: as alterações foram desfeitas.", false);
        }
        catch (Exception ex) when (ex is DbException or IOException or InvalidOperationException)
        {
            _notify((commit ? "COMMIT" : "ROLLBACK") + " falhou: " + (ex is DbException failure ? client.Dialect.Describe(failure) : Describe(ex)), true);
        }

        PostState(tab, null);
    }

    private async Task SetModeAsync(DbTab tab, bool manual)
    {
        if (tab.Client is not { } client || tab.Running is not null)
        {
            return;
        }

        if (!manual && client.Pending > 0 && !await ConfirmAsync(tab, "COMMIT", $"Voltar para o modo Auto grava (COMMIT) as {client.Pending} alteração(ões) pendente(s)"))
        {
            PostState(tab, null);
            return;
        }

        try
        {
            await client.SetManualCommitAsync(manual, CancellationToken.None);
        }
        catch (Exception ex) when (ex is DbException or IOException or InvalidOperationException)
        {
            _notify("Não foi possível trocar o modo de transação: " + (ex is DbException failure ? client.Dialect.Describe(failure) : Describe(ex)), true);
        }

        PostState(tab, null);
    }

    // ------------------------------------------------------------------ página

    private void PostState(DbTab tab, string? message)
    {
        _workspace.Send(new
        {
            type = "dbState",
            id = tab.Id,
            state = tab.State.ToString().ToLowerInvariant(),
            message,
            server = tab.Client?.Product,
            database = tab.Client?.CurrentDatabase,
            user = tab.User,
            manual = tab.Client?.ManualCommit ?? false,
            pending = tab.Client?.Pending ?? 0,
            tunnel = tab.Forward is not null,
        });
    }

    /// <summary>Bancos, tabelas e colunas (com o tipo), para o autocompletar do editor.</summary>
    private async Task PostSchemaAsync(DbTab tab)
    {
        try
        {
            var reader = await ReadOnlyAsync(tab, CancellationToken.None);
            var names = await reader.DatabasesAsync(CancellationToken.None);
            var system = names.Where(reader.Dialect.IsSystem).ToList();
            _workspace.Send(new { type = "dbSpaces", id = tab.Id, names, system }); // a lista de bancos não espera a leitura das colunas
            var result = await reader.RunAsync(reader.Dialect.SchemaSql, 120_000, CancellationToken.None);
            var databases = new Dictionary<string, Dictionary<string, List<string[]>>>(StringComparer.Ordinal);
            foreach (var row in result.Rows)
            {
                if (!databases.TryGetValue(row[0] ?? "", out var tables))
                {
                    databases[row[0] ?? ""] = tables = new Dictionary<string, List<string[]>>(StringComparer.Ordinal);
                }

                if (!tables.TryGetValue(row[1] ?? "", out var columns))
                {
                    tables[row[1] ?? ""] = columns = [];
                }

                columns.Add([row[2] ?? "", row[3] ?? "", row[4] ?? ""]);
            }

            tab.Schema = databases;
            _workspace.Send(new { type = "dbSchema", id = tab.Id, current = tab.Client?.CurrentDatabase, names, system, databases });
        }
        catch (Exception ex) when (ex is DbException or IOException or InvalidOperationException or OperationCanceledException or SocketException)
        {
            Log.Error("Banco: ler estrutura para o autocompletar", ex);
        }
    }

    /// <summary>A lista de bancos (ou schemas) para o seletor da aba, relida do servidor.</summary>
    private async Task PostSpacesAsync(DbTab tab)
    {
        try
        {
            var reader = await ReadOnlyAsync(tab, CancellationToken.None);
            var names = await reader.DatabasesAsync(CancellationToken.None);
            _workspace.Send(new { type = "dbSpaces", id = tab.Id, names, system = names.Where(reader.Dialect.IsSystem).ToList() });
        }
        catch (Exception ex) when (ex is DbException or IOException or InvalidOperationException or OperationCanceledException or SocketException)
        {
            Log.Error("Banco: listar bancos para o seletor", ex);
        }
    }

    // O último banco usado em cada sessão salva: a aba reabre nele, como no DBeaver.
    private string SpacePath(SessionEntry entry) => Path.Combine(_scripts, entry.Id.ToString("N") + ".space");

    private void RememberSpace(DbTab tab)
    {
        if (tab.Client?.CurrentDatabase is not { Length: > 0 } space || tab.Dialect.UseSql(space) is null || !_sessions.Contains(tab.Entry.Id))
        {
            return;
        }

        try
        {
            Directory.CreateDirectory(_scripts);
            File.WriteAllText(SpacePath(tab.Entry), space);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Error("Banco: guardar o banco em uso", ex);
        }
    }

    private async Task RestoreSpaceAsync(DbTab tab, DatabaseClient client)
    {
        try
        {
            if (!_sessions.Contains(tab.Entry.Id) || !File.Exists(SpacePath(tab.Entry)))
            {
                return;
            }

            var space = File.ReadAllText(SpacePath(tab.Entry)).Trim();
            if (space.Length > 0 && space != client.CurrentDatabase && tab.Dialect.UseSql(space) is { } use)
            {
                await client.RunAsync(use, 1, CancellationToken.None);
            }
        }
        catch (Exception ex) when (ex is DbException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            // o banco foi apagado ou a conta perdeu o acesso: a aba fica onde a sessão manda
        }
    }

    private void Export(string name, string text)
    {
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            FileName = string.IsNullOrWhiteSpace(name) ? "resultado.csv" : name,
            Filter = Path.GetExtension(name).ToLowerInvariant() switch
            {
                ".sql" => "Script SQL (*.sql)|*.sql|Todos os arquivos|*.*",
                ".txt" => "Texto (*.txt)|*.txt|Todos os arquivos|*.*",
                ".html" => "Página HTML (*.html)|*.html|Todos os arquivos|*.*",
                ".json" => "JSON (*.json)|*.json|Todos os arquivos|*.*",
                _ => "CSV (*.csv)|*.csv|Todos os arquivos|*.*",
            },
        };
        if (dialog.ShowDialog(_owner) != true)
        {
            return;
        }

        try
        {
            File.WriteAllText(dialog.FileName, text, new UTF8Encoding(true)); // com BOM: o Excel abre com os acentos certos
            _notify("Salvo em " + dialog.FileName, false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _notify("Não foi possível salvar: " + ex.Message, true);
        }
    }

    // ------------------------------------------------------------------ script de cada sessão

    private string ScriptPath(SessionEntry entry) => Path.Combine(_scripts, entry.Id.ToString("N") + ".sql");

    private string ReadScript(SessionEntry entry)
    {
        try
        {
            return File.Exists(ScriptPath(entry)) ? File.ReadAllText(ScriptPath(entry)) : "";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return "";
        }
    }

    private void SaveScript(SessionEntry entry, string text)
    {
        if (!_sessions.Contains(entry.Id))
        {
            return; // conexão rápida: nada fica guardado
        }

        try
        {
            Directory.CreateDirectory(_scripts);
            File.WriteAllText(ScriptPath(entry), text);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Error("Banco: salvar script", ex);
        }
    }

    private static string Text(JsonElement msg, string name) =>
        msg.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";

    private static string Describe(Exception ex) => ex is AggregateException { InnerException: { } inner } ? inner.Message : ex.Message;

    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            return ((IPEndPoint)listener.LocalEndpoint).Port;
        }
        finally
        {
            listener.Stop();
        }
    }
}
