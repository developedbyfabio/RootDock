using System.Text.Json;
using System.Text.Json.Nodes;

namespace RootDock.Core.Sessions;

/// <summary>Arquivo de sessões inválido. O arquivo original é preservado; nada é sobrescrito.</summary>
public sealed class SessionStoreCorruptedException(string path, Exception inner)
    : Exception($"O arquivo de sessões '{path}' está inválido e não foi alterado. Corrija-o ou restaure o backup '{path}.bak'.", inner)
{
    public string FilePath { get; } = path;
}

/// <summary>Lê e grava o arquivo de sessões (JSON) com escrita atômica e backup da versão anterior.</summary>
public sealed class SessionStore
{
    internal static readonly JsonSerializerOptions JsonOptions = Serialization.RootDockJson.Options;

    private readonly string _path;
    private readonly object _gate = new();

    public SessionStore(string path)
    {
        _path = path;
    }

    public string FilePath => _path;

    public SessionDocument Load()
    {
        lock (_gate)
        {
            if (!File.Exists(_path))
            {
                return new SessionDocument();
            }

            try
            {
                // Cada sessão é lida à parte: uma que esta versão não entende (por exemplo, um tipo criado por uma
                // versão mais nova) fica guardada como veio e volta para o arquivo ao gravar, sem derrubar as outras.
                var root = JsonNode.Parse(File.ReadAllText(_path), documentOptions: new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
                if (root is null)
                {
                    return new SessionDocument();
                }

                if (root is not JsonObject top)
                {
                    throw new JsonException("O arquivo de sessões não é um objeto JSON.");
                }

                var key = top.Select(p => p.Key).FirstOrDefault(k => k.Equals("sessions", StringComparison.OrdinalIgnoreCase));
                var items = key is null ? null : top[key] as JsonArray;
                if (key is not null)
                {
                    top.Remove(key);
                }

                var document = top.Deserialize<SessionDocument>(JsonOptions) ?? new SessionDocument();
                foreach (var item in items ?? [])
                {
                    try
                    {
                        if (item.Deserialize<SessionEntry>(JsonOptions) is { } entry)
                        {
                            document.Sessions.Add(entry);
                        }
                    }
                    catch (JsonException) when (item is JsonObject)
                    {
                        document.Unreadable.Add(item.ToJsonString());
                    }
                }

                Normalize(document);
                return document;
            }
            catch (JsonException ex)
            {
                throw new SessionStoreCorruptedException(_path, ex);
            }
        }
    }

    public void Save(SessionDocument document)
    {
        lock (_gate)
        {
            Normalize(document);
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            var temp = _path + ".tmp";
            using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                if (document.Unreadable.Count == 0)
                {
                    JsonSerializer.Serialize(stream, document, JsonOptions);
                }
                else
                {
                    // As sessões que esta versão não entendeu voltam para o arquivo exatamente como estavam.
                    var root = JsonSerializer.SerializeToNode(document, JsonOptions)!.AsObject();
                    var sessions = root["sessions"] as JsonArray ?? [];
                    root["sessions"] ??= sessions;
                    foreach (var raw in document.Unreadable)
                    {
                        sessions.Add(JsonNode.Parse(raw));
                    }

                    using var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true, Encoder = JsonOptions.Encoder });
                    root.WriteTo(writer, JsonOptions);
                }

                stream.Flush(flushToDisk: true);
            }

            if (File.Exists(_path))
            {
                // Troca atômica mantendo a versão anterior em .bak.
                File.Replace(temp, _path, _path + ".bak", ignoreMetadataErrors: true);
            }
            else
            {
                File.Move(temp, _path);
            }
        }
    }

    private static void Normalize(SessionDocument document)
    {
        document.Folders = document.Folders
            .Select(FolderPaths.Normalize)
            .Where(f => f.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        foreach (var session in document.Sessions)
        {
            session.FolderPath = FolderPaths.Normalize(session.FolderPath);
        }
    }
}
