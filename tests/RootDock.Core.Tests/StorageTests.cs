using System.Security.Cryptography;
using System.Text;
using RootDock.Core.Security;
using RootDock.Core.Sessions;

namespace RootDock.Core.Tests;

public sealed class StorageTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "rootdock-tests-" + Guid.NewGuid().ToString("N"));

    public StorageTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public void SessionStore_round_trips_and_keeps_backup()
    {
        var store = new SessionStore(Path.Combine(_dir, "sessions.json"));
        var document = new SessionDocument();
        document.Sessions.Add(new SessionEntry { Name = "web", Host = "10.0.0.5", FolderPath = @"A\B", Environment = SessionEnvironment.Production });
        store.Save(document);
        document.Sessions.Add(new SessionEntry { Name = "db", Host = "10.0.0.6" });
        store.Save(document);

        var loaded = store.Load();

        Assert.Equal(2, loaded.Sessions.Count);
        Assert.Equal("A/B", loaded.Sessions[0].FolderPath);
        Assert.Equal(SessionEnvironment.Production, loaded.Sessions[0].Environment);
        Assert.True(File.Exists(store.FilePath + ".bak"));
    }

    [Fact]
    public void SessionStore_never_overwrites_a_corrupted_file()
    {
        var path = Path.Combine(_dir, "sessions.json");
        File.WriteAllText(path, "{ isto não é json");
        var store = new SessionStore(path);

        Assert.Throws<SessionStoreCorruptedException>(() => store.Load());
        Assert.Equal("{ isto não é json", File.ReadAllText(path));
    }

    /// <summary>Um tipo de sessão criado por uma versão mais nova não derruba as outras, e não se perde ao gravar.</summary>
    [Fact]
    public void SessionStore_keeps_sessions_it_cannot_read()
    {
        var path = Path.Combine(_dir, "sessions.json");
        File.WriteAllText(path, """
            {
              "version": 1,
              "folders": [ "Clientes" ],
              "sessions": [
                { "id": "11111111-1111-1111-1111-111111111111", "name": "web", "kind": "Ssh", "host": "web.exemplo", "port": 22, "folderPath": "Clientes" },
                { "id": "22222222-2222-2222-2222-222222222222", "name": "do futuro", "kind": "Holograma", "host": "x.exemplo", "port": 1, "novidade": { "a": [1, 2] } },
                { "id": "33333333-3333-3333-3333-333333333333", "name": "banco", "kind": "Database", "databaseEngine": "PostgreSql", "host": "pg.exemplo", "port": 5432 }
              ],
              "manualOrder": true
            }
            """);
        var store = new SessionStore(path);

        var loaded = store.Load();
        Assert.Equal(["web", "banco"], loaded.Sessions.Select(s => s.Name));
        Assert.Equal(RootDock.Core.Database.DbEngine.PostgreSql, loaded.Sessions[1].DatabaseEngine);
        Assert.True(loaded.ManualOrder);
        Assert.Equal(["Clientes"], loaded.Folders);
        Assert.Single(loaded.Unreadable);

        loaded.Sessions[0].Name = "web 2";
        store.Save(loaded);

        var text = File.ReadAllText(path);
        Assert.Contains("\"kind\": \"Holograma\"", text);
        Assert.Contains("\"novidade\"", text);
        Assert.Contains("\"databaseEngine\": \"PostgreSql\"", text);
        var again = store.Load();
        Assert.Equal(["web 2", "banco"], again.Sessions.Select(s => s.Name));
        Assert.Single(again.Unreadable);
        store.Save(again);
        Assert.Single(store.Load().Unreadable); // gravar de novo não duplica nem perde
    }

    [Fact]
    public void SessionStore_reads_files_without_sessions_and_rejects_non_objects()
    {
        var path = Path.Combine(_dir, "sessions.json");
        File.WriteAllText(path, "{ \"version\": 1 }");
        Assert.Empty(new SessionStore(path).Load().Sessions);
        File.WriteAllText(path, "[1, 2]");
        Assert.Throws<SessionStoreCorruptedException>(() => new SessionStore(path).Load());
        File.WriteAllText(path, "{ \"sessions\": [ { \"name\": \"a\", \"port\": \"texto\" ] }");
        Assert.Throws<SessionStoreCorruptedException>(() => new SessionStore(path).Load());
    }

    [Fact]
    public void KnownHosts_trust_then_detect_changed_key()
    {
        var store = new KnownHostsStore(Path.Combine(_dir, "known_hosts"));
        var key = FakeKeyBlob("ssh-ed25519", 1);
        var other = FakeKeyBlob("ssh-ed25519", 2);

        Assert.Equal(HostKeyStatus.Unknown, store.Check("Server.Local", 2222, key, "ssh-ed25519").Status);

        store.Trust("Server.Local", 2222, key, "ssh-ed25519");

        Assert.Equal(HostKeyStatus.Trusted, store.Check("server.local", 2222, key, "ssh-ed25519").Status);
        Assert.Equal(HostKeyStatus.Changed, store.Check("server.local", 2222, other, "ssh-ed25519").Status);
        Assert.Equal(HostKeyStatus.Unknown, store.Check("server.local", 22, key, "ssh-ed25519").Status);
        Assert.StartsWith("[server.local]:2222 ssh-ed25519 ", File.ReadAllText(Path.Combine(_dir, "known_hosts")));
    }

    [Fact]
    public void Settings_survive_a_corrupted_file_using_the_backup()
    {
        var path = Path.Combine(_dir, "settings.json");
        var store = new RootDock.Core.Settings.SettingsStore(path);
        var settings = new RootDock.Core.Settings.AppSettings { FontSize = 17 };
        settings.FavoriteCommands.Add("df");
        store.Save(settings);
        settings.FontSize = 18;
        store.Save(settings); // a versão 17 vira o .bak

        File.WriteAllText(path, "{ \"fontSize\": 1"); // gravação interrompida

        var loaded = store.Load();

        Assert.Equal(17, loaded.FontSize);
        Assert.Equal(["df"], loaded.FavoriteCommands);
        Assert.True(File.Exists(path + ".bad")); // o arquivo quebrado é guardado, não apagado
    }

    [Fact]
    public void KnownHosts_key_of_another_type_is_not_treated_as_new_server()
    {
        // Um intermediário que ofereça só um tipo ainda não salvo não pode cair no diálogo de "servidor novo".
        var store = new KnownHostsStore(Path.Combine(_dir, "known_hosts"));
        store.Trust("server.local", 22, FakeKeyBlob("ssh-ed25519", 1), "ssh-ed25519");

        var check = store.Check("server.local", 22, FakeKeyBlob("ecdsa-sha2-nistp256", 7), "ecdsa-sha2-nistp256");

        Assert.Equal(HostKeyStatus.OtherKeyType, check.Status);
        Assert.Equal(["ssh-ed25519"], check.KnownKeyTypes);
        Assert.Equal(["ssh-ed25519"], store.KnownKeyTypes("server.local", 22));
        Assert.Empty(store.KnownKeyTypes("outro.local", 22));
    }

    [Fact]
    public void KnownHosts_reads_hashed_openssh_entries()
    {
        var key = FakeKeyBlob("ssh-rsa", 3);
        var salt = RandomNumberGenerator.GetBytes(20);
        var hash = HMACSHA1.HashData(salt, Encoding.ASCII.GetBytes("10.1.2.3"));
        var openSsh = Path.Combine(_dir, "openssh_known_hosts");
        File.WriteAllText(openSsh, $"|1|{Convert.ToBase64String(salt)}|{Convert.ToBase64String(hash)} ssh-rsa {Convert.ToBase64String(key)}\n");
        var store = new KnownHostsStore(Path.Combine(_dir, "known_hosts"), [openSsh]);

        var check = store.Check("10.1.2.3", 22, key, "rsa-sha2-512");

        Assert.Equal(HostKeyStatus.Trusted, check.Status);
        Assert.Equal("ssh-rsa", check.KeyType);
    }

    private static byte[] FakeKeyBlob(string type, byte seed)
    {
        var name = Encoding.ASCII.GetBytes(type);
        var blob = new byte[4 + name.Length + 32];
        blob[3] = (byte)name.Length;
        name.CopyTo(blob, 4);
        blob.AsSpan(4 + name.Length).Fill(seed);
        return blob;
    }
}
