namespace RootDock.Core.Sessions;

public enum MoveCheck
{
    /// <summary>Pode mover.</summary>
    Allowed,

    /// <summary>Já está nesse lugar: nada a fazer.</summary>
    NoChange,

    /// <summary>Pasta para dentro dela mesma ou de uma subpasta.</summary>
    IntoItself,

    /// <summary>O destino já tem uma pasta com esse nome: o conteúdo será mesclado.</summary>
    WouldMerge,

    /// <summary>Origem inexistente (sessão ou pasta removida).</summary>
    NotFound,
}

/// <summary>Estado de pastas e posições das sessões, para desfazer uma reorganização.</summary>
public sealed class OrganizationSnapshot
{
    internal OrganizationSnapshot(List<string> folders, Dictionary<Guid, string> sessionFolders, List<Guid> sessionOrder, bool manualOrder)
    {
        Folders = folders;
        SessionFolders = sessionFolders;
        SessionOrder = sessionOrder;
        ManualOrder = manualOrder;
    }

    internal List<string> Folders { get; }

    internal Dictionary<Guid, string> SessionFolders { get; }

    internal List<Guid> SessionOrder { get; }

    internal bool ManualOrder { get; }
}

/// <summary>
/// Reorganização da árvore de sessões (mover sessões e pastas, renomear pastas).
/// Pastas são caminhos ("A/B"); mover uma pasta reescreve o prefixo dela e de tudo abaixo.
/// </summary>
public static class SessionOrganizer
{
    public static OrganizationSnapshot Capture(SessionDocument document) =>
        new([.. document.Folders], document.Sessions.ToDictionary(s => s.Id, s => s.FolderPath),
            [.. document.Sessions.Select(s => s.Id)], document.ManualOrder);

    /// <summary>Volta pastas, posições e ordem ao estado capturado. Sessões criadas depois ficam onde estão (no fim).</summary>
    public static void Restore(SessionDocument document, OrganizationSnapshot snapshot)
    {
        document.Folders = [.. snapshot.Folders];
        document.ManualOrder = snapshot.ManualOrder;
        foreach (var session in document.Sessions)
        {
            if (snapshot.SessionFolders.TryGetValue(session.Id, out var folder))
            {
                session.FolderPath = folder;
            }
        }

        var rank = new Dictionary<Guid, int>();
        for (var i = 0; i < snapshot.SessionOrder.Count; i++)
        {
            rank[snapshot.SessionOrder[i]] = i;
        }

        // OrderBy é estável: quem não estava na captura mantém a ordem relativa, depois dos demais.
        var ordered = document.Sessions.OrderBy(s => rank.GetValueOrDefault(s.Id, int.MaxValue)).ToList();
        document.Sessions.Clear();
        document.Sessions.AddRange(ordered);
    }

    // ------------------------------------------------------------------ ordem manual

    /// <summary>Compara caminhos nível a nível pelo nome (a ordem alfabética em que a árvore é exibida).</summary>
    private static readonly Comparison<string> ByLevelName = (a, b) =>
    {
        var x = a.Split('/');
        var y = b.Split('/');
        for (var i = 0; i < Math.Min(x.Length, y.Length); i++)
        {
            var c = string.Compare(x[i], y[i], StringComparison.CurrentCultureIgnoreCase);
            if (c != 0)
            {
                return c;
            }
        }

        return x.Length.CompareTo(y.Length);
    };

    /// <summary>
    /// Liga a ordem manual sem mudar nada na tela: grava nas listas a ordem alfabética que estava
    /// sendo exibida. Se já estava ligada, só inclui na lista as pastas que existiam por causa de
    /// alguma sessão (para terem uma posição).
    /// </summary>
    public static void EnsureManualOrder(SessionDocument document)
    {
        var folders = document.Folders
            .Select(FolderPaths.Normalize)
            .Where(f => f.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (!document.ManualOrder)
        {
            var sorted = document.Sessions.OrderBy(s => s.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
            document.Sessions.Clear();
            document.Sessions.AddRange(sorted);
            folders = [.. document.AllFolders()];
            folders.Sort(ByLevelName);
            document.Folders = folders;
            document.ManualOrder = true;
            return;
        }

        var known = new HashSet<string>(folders, StringComparer.OrdinalIgnoreCase);
        var missing = document.AllFolders().Where(f => !known.Contains(f)).ToList();
        missing.Sort(ByLevelName);
        folders.AddRange(missing);
        document.Folders = folders;
    }

    /// <summary>
    /// Posição de cada pasta entre as irmãs, para a árvore (ordem manual). Pasta fora da lista
    /// fica depois das demais, em ordem alfabética (quem chama desempata pelo nome).
    /// </summary>
    public static IReadOnlyDictionary<string, int> FolderRanks(SessionDocument document)
    {
        var ranks = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var folder in document.Folders)
        {
            ranks.TryAdd(FolderPaths.Normalize(folder), ranks.Count);
        }

        return ranks;
    }

    /// <summary>
    /// Põe as sessões na pasta <paramref name="targetFolder"/>, antes ou depois da sessão
    /// <paramref name="anchor"/> (null: no fim da pasta). Serve para reordenar dentro da mesma pasta
    /// e para mover escolhendo a posição. Retorna false se nada mudou.
    /// </summary>
    public static bool PlaceSessions(SessionDocument document, IReadOnlyCollection<Guid> ids, string targetFolder, Guid? anchor, bool after)
    {
        if (!document.Sessions.Any(s => ids.Contains(s.Id)))
        {
            return false;
        }

        var backup = Capture(document);
        EnsureManualOrder(document);
        var target = FolderPaths.Normalize(targetFolder);
        var before = document.Sessions.Select(s => (s.Id, s.FolderPath)).ToList();
        var moving = document.Sessions.Where(s => ids.Contains(s.Id)).ToList();
        var siblings = document.Sessions.Where(s => !ids.Contains(s.Id) && Same(s.FolderPath, target)).ToList();

        // Vaga entre as sessões que ficam na pasta (0 = antes da primeira).
        var slot = siblings.Count;
        if (anchor is Guid anchorId)
        {
            var index = siblings.FindIndex(s => s.Id == anchorId);
            if (index >= 0)
            {
                slot = after ? index + 1 : index;
            }
            else
            {
                // A âncora é uma das arrastadas: vale o lugar onde ela estava.
                var position = document.Sessions.FindIndex(s => s.Id == anchorId);
                if (position >= 0)
                {
                    slot = document.Sessions.Take(position).Count(siblings.Contains);
                }
            }
        }

        document.Sessions.RemoveAll(s => ids.Contains(s.Id));
        foreach (var session in moving)
        {
            session.FolderPath = target;
        }

        var insertAt = slot < siblings.Count
            ? document.Sessions.IndexOf(siblings[slot])
            : siblings.Count > 0 ? document.Sessions.IndexOf(siblings[^1]) + 1 : document.Sessions.Count;
        document.Sessions.InsertRange(insertAt, moving);
        EnsureFolder(document, target);

        if (before.SequenceEqual(document.Sessions.Select(s => (s.Id, s.FolderPath))))
        {
            Restore(document, backup);
            return false;
        }

        return true;
    }

    /// <summary>
    /// Põe a pasta dentro de <paramref name="targetParent"/>, antes ou depois da pasta irmã
    /// <paramref name="anchorFolder"/> (null: no fim). Reordena no mesmo nível ou move escolhendo a
    /// posição. Retorna o caminho final, ou null se nada mudou ou o movimento não é possível.
    /// </summary>
    public static string? PlaceFolder(SessionDocument document, string folder, string targetParent, string? anchorFolder, bool after)
    {
        var source = FolderPaths.Normalize(folder);
        var parent = FolderPaths.Normalize(targetParent);
        var check = CheckMoveFolder(document, source, parent);
        if (check is MoveCheck.IntoItself or MoveCheck.NotFound)
        {
            return null;
        }

        var backup = Capture(document);
        EnsureManualOrder(document);
        var before = Siblings(document, parent);
        var destination = source;
        if (check != MoveCheck.NoChange)
        {
            destination = Combine(parent, FolderPaths.LeafName(source));
            Rewrite(document, source, destination);
        }

        var anchorPath = anchorFolder is null ? null : FolderPaths.Normalize(anchorFolder);
        if (anchorPath is null || !Same(anchorPath, source))
        {
            document.Folders.RemoveAll(f => Same(f, destination));
            var at = anchorPath is null ? -1 : document.Folders.FindIndex(f => Same(f, anchorPath));
            if (at < 0)
            {
                document.Folders.Add(destination);
            }
            else
            {
                document.Folders.Insert(after ? at + 1 : at, destination);
            }
        }

        if (check == MoveCheck.NoChange && before.SequenceEqual(Siblings(document, parent), StringComparer.OrdinalIgnoreCase))
        {
            Restore(document, backup);
            return null;
        }

        return destination;
    }

    /// <summary>Volta as sessões e as subpastas diretas de uma pasta ("" = raiz) à ordem alfabética.</summary>
    public static bool SortByName(SessionDocument document, string folder)
    {
        if (!document.ManualOrder)
        {
            return false; // já é tudo alfabético
        }

        EnsureManualOrder(document);
        var path = FolderPaths.Normalize(folder);
        var changed = false;

        var sessionSlots = Enumerable.Range(0, document.Sessions.Count).Where(i => Same(document.Sessions[i].FolderPath, path)).ToList();
        var sessions = sessionSlots.Select(i => document.Sessions[i]).OrderBy(s => s.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        for (var i = 0; i < sessionSlots.Count; i++)
        {
            changed |= !ReferenceEquals(document.Sessions[sessionSlots[i]], sessions[i]);
            document.Sessions[sessionSlots[i]] = sessions[i];
        }

        var folderSlots = Enumerable.Range(0, document.Folders.Count).Where(i => Same(FolderPaths.Parent(document.Folders[i]), path)).ToList();
        var folders = folderSlots.Select(i => document.Folders[i]).OrderBy(FolderPaths.LeafName, StringComparer.CurrentCultureIgnoreCase).ToList();
        for (var i = 0; i < folderSlots.Count; i++)
        {
            changed |= !Same(document.Folders[folderSlots[i]], folders[i]);
            document.Folders[folderSlots[i]] = folders[i];
        }

        return changed;
    }

    private static List<string> Siblings(SessionDocument document, string parent) =>
        document.Folders.Where(f => Same(FolderPaths.Parent(f), parent)).ToList();

    public static MoveCheck CheckMoveSession(SessionDocument document, Guid sessionId, string targetFolder)
    {
        var session = document.Sessions.FirstOrDefault(s => s.Id == sessionId);
        if (session is null)
        {
            return MoveCheck.NotFound;
        }

        return Same(session.FolderPath, FolderPaths.Normalize(targetFolder)) ? MoveCheck.NoChange : MoveCheck.Allowed;
    }

    public static bool MoveSession(SessionDocument document, Guid sessionId, string targetFolder)
    {
        if (CheckMoveSession(document, sessionId, targetFolder) != MoveCheck.Allowed)
        {
            return false;
        }

        var target = FolderPaths.Normalize(targetFolder);
        var session = document.Sessions.First(s => s.Id == sessionId);
        session.FolderPath = target;
        if (document.ManualOrder)
        {
            // Ordem manual: quem chega numa pasta entra no fim dela.
            document.Sessions.Remove(session);
            document.Sessions.Add(session);
        }

        EnsureFolder(document, target);
        return true;
    }

    public static MoveCheck CheckMoveFolder(SessionDocument document, string folder, string targetParent)
    {
        var source = FolderPaths.Normalize(folder);
        var parent = FolderPaths.Normalize(targetParent);
        if (source.Length == 0 || !Exists(document, source))
        {
            return MoveCheck.NotFound;
        }

        if (Same(source, parent) || IsInside(parent, source))
        {
            return MoveCheck.IntoItself;
        }

        if (Same(FolderPaths.Parent(source), parent))
        {
            return MoveCheck.NoChange;
        }

        var destination = Combine(parent, FolderPaths.LeafName(source));
        return Exists(document, destination) ? MoveCheck.WouldMerge : MoveCheck.Allowed;
    }

    /// <summary>Move a pasta (com subpastas e sessões) para dentro de <paramref name="targetParent"/>. Retorna o novo caminho.</summary>
    public static string? MoveFolder(SessionDocument document, string folder, string targetParent)
    {
        var check = CheckMoveFolder(document, folder, targetParent);
        if (check is not (MoveCheck.Allowed or MoveCheck.WouldMerge))
        {
            return null;
        }

        var source = FolderPaths.Normalize(folder);
        var destination = Combine(FolderPaths.Normalize(targetParent), FolderPaths.LeafName(source));
        Rewrite(document, source, destination);
        if (document.ManualOrder && check == MoveCheck.Allowed)
        {
            // Ordem manual: a pasta que chega entra no fim das irmãs.
            document.Folders.RemoveAll(f => Same(f, destination));
            document.Folders.Add(destination);
        }

        return destination;
    }

    /// <summary>Renomeia a pasta. Falha (retorna motivo) se o nome for inválido ou já existir no mesmo nível.</summary>
    public static string? RenameFolder(SessionDocument document, string folder, string newName, out string? error)
    {
        error = null;
        var source = FolderPaths.Normalize(folder);
        var name = newName.Trim();
        if (name.Length == 0 || name.Contains('/') || name.Contains('\\'))
        {
            error = "Use um nome sem \"/\" nem \"\\\".";
            return null;
        }

        if (!Exists(document, source))
        {
            error = "A pasta não existe mais.";
            return null;
        }

        var destination = Combine(FolderPaths.Parent(source), name);
        if (Same(destination, source) && destination == source)
        {
            return source;
        }

        // Só muda maiúsculas/minúsculas: permitido. Outro nome já existente: recusado.
        if (!Same(destination, source) && Exists(document, destination))
        {
            error = $"Já existe uma pasta \"{name}\" neste nível.";
            return null;
        }

        Rewrite(document, source, destination);
        return destination;
    }

    /// <summary>Caminho equivalente depois de mover/renomear <paramref name="from"/> para <paramref name="to"/>.</summary>
    public static string Remap(string path, string from, string to)
    {
        if (Same(path, from))
        {
            return to;
        }

        return IsInside(path, from) ? to + path[from.Length..] : path;
    }

    /// <summary>Verdadeiro se <paramref name="path"/> está dentro de <paramref name="folder"/> (não igual).</summary>
    public static bool IsInside(string path, string folder) =>
        folder.Length > 0 && path.Length > folder.Length &&
        path.StartsWith(folder + "/", StringComparison.OrdinalIgnoreCase);

    private static void Rewrite(SessionDocument document, string from, string to)
    {
        document.Folders = document.Folders
            .Select(f => Remap(FolderPaths.Normalize(f), from, to))
            .Append(to)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        foreach (var session in document.Sessions)
        {
            session.FolderPath = Remap(FolderPaths.Normalize(session.FolderPath), from, to);
        }
    }

    private static void EnsureFolder(SessionDocument document, string folder)
    {
        if (folder.Length > 0 && !document.Folders.Contains(folder, StringComparer.OrdinalIgnoreCase))
        {
            document.Folders.Add(folder);
        }
    }

    private static bool Exists(SessionDocument document, string folder) =>
        document.AllFolders().Contains(folder, StringComparer.OrdinalIgnoreCase);

    private static string Combine(string parent, string name) => parent.Length == 0 ? name : parent + "/" + name;

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}
