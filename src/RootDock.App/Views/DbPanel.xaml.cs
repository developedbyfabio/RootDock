using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using RootDock.App.Database;
using RootDock.App.Services;
using RootDock.Core.Database;
using Wpf.Ui.Controls;
using MenuItem = System.Windows.Controls.MenuItem;
using TextBlock = System.Windows.Controls.TextBlock;
using TreeViewItem = System.Windows.Controls.TreeViewItem;

namespace RootDock.App.Views;

/// <summary>
/// A estrutura do banco da aba em foco (bancos, tabelas, colunas e índices), no lugar do painel de arquivos.
/// Lê por uma conexão somente leitura à parte, então não espera o comando que estiver rodando na aba.
/// </summary>
public partial class DbPanel : UserControl
{
    private DbService? _service;
    private DbTab? _tab;
    private string? _shown; // o que está desenhado: aba + estado + banco atual
    private int _generation;

    public DbPanel()
    {
        InitializeComponent();
    }

    /// <summary>Mostra a estrutura da aba (null = nenhuma aba de banco em foco).</summary>
    public void Show(DbService service, DbTab? tab, bool force = false)
    {
        _service = service;
        var key = tab is null ? null : $"{tab.Id}|{tab.State}|{tab.Client?.CurrentDatabase}";
        if (!force && ReferenceEquals(tab, _tab) && key == _shown)
        {
            return;
        }

        _tab = tab;
        _shown = key;
        _ = LoadAsync();
    }

    private async Task LoadAsync()
    {
        var generation = ++_generation;
        var tab = _tab;
        Tree.Items.Clear();
        TitleText.Text = tab?.Entry.Name ?? "";
        ServerText.Text = "";
        if (tab is null || _service is null || tab.State != DbTabState.Connected)
        {
            Empty(tab is null ? "" : tab.State == DbTabState.Connecting ? "Conectando ao banco..." : "Banco desconectado.");
            return;
        }

        Empty("Carregando...");
        try
        {
            var client = await _service.ReadOnlyAsync(tab, CancellationToken.None);
            var databases = await client.DatabasesAsync(CancellationToken.None);
            if (generation != _generation)
            {
                return;
            }

            var dialect = client.Dialect;
            ServerText.Text = $"{client.Product} · {tab.User}";
            var current = tab.Client?.CurrentDatabase;

            // Como no DBeaver: os bancos da pessoa de um lado; usuários, administração e sistema à parte.
            var own = Group(SymbolRegular.Database20, dialect.Spaces, databases.Count(d => !dialect.IsSystem(d)).ToString(CultureInfo.InvariantCulture));
            foreach (var database in databases.Where(d => !dialect.IsSystem(d)).OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
            {
                own.Items.Add(DatabaseItem(tab, dialect, database, current));
            }

            own.IsExpanded = true;
            Tree.Items.Add(own);

            if (dialect.UsersSql is not null)
            {
                var users = Group(SymbolRegular.People20, "Usuários", null);
                users.Tag = new UsersNode();
                users.Items.Add(Placeholder());
                users.Expanded += OnExpand;
                Tree.Items.Add(users);
            }

            var admin = Group(SymbolRegular.Wrench20, "Administrar", null);
            foreach (var shortcut in dialect.Shortcuts.Where(item => !item.System))
            {
                admin.Items.Add(Shortcut(tab, Icon(shortcut.Icon), shortcut.Name, shortcut.Detail, shortcut.Sql));
            }

            Tree.Items.Add(admin);

            var system = Group(SymbolRegular.Info20, "Informações do sistema", null);
            foreach (var database in databases.Where(dialect.IsSystem).OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
            {
                system.Items.Add(DatabaseItem(tab, dialect, database, current));
            }

            foreach (var shortcut in dialect.Shortcuts.Where(item => item.System))
            {
                system.Items.Add(Shortcut(tab, Icon(shortcut.Icon), shortcut.Name, shortcut.Detail, shortcut.Sql));
            }

            Tree.Items.Add(system);

            Empty(databases.Count == 0 ? $"Este usuário não enxerga nenhum {dialect.Space}." : null);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (generation == _generation)
            {
                Log.Error("Banco: listar estrutura", ex);
                Empty("Não foi possível ler a estrutura: " + ex.Message);
            }
        }
    }

    private async void OnExpand(object sender, RoutedEventArgs e)
    {
        if (!ReferenceEquals(e.OriginalSource, sender) || sender is not TreeViewItem item || item.Items.Count != 1 || item.Items[0] is not TreeViewItem { Tag: null } placeholder
            || _service is null || _tab is not { } tab)
        {
            return;
        }

        var generation = _generation;
        try
        {
            var client = await _service.ReadOnlyAsync(tab, CancellationToken.None);
            var dialect = client.Dialect;
            if (item.Tag is UsersNode)
            {
                var result = await client.RunAsync(dialect.UsersSql ?? "", 2000, CancellationToken.None);
                if (generation != _generation)
                {
                    return;
                }

                item.Items.Clear();
                foreach (var row in result.Rows)
                {
                    var (user, detail) = (row[0] ?? "", row.Length > 1 ? row[1] ?? "" : "");
                    var child = Shortcut(tab, SymbolRegular.Person20, user.Length == 0 ? "(anônimo)" : user, detail, dialect.UserDetailSql(user, detail));
                    child.ToolTip = "Dois cliques mostram os privilégios desta conta.";
                    item.Items.Add(child);
                }

                if (result.Rows.Count == 0)
                {
                    item.Items.Add(Note("nenhum usuário"));
                }
            }
            else if (item.Tag is DatabaseNode database)
            {
                var tables = await client.TablesAsync(database.Name, CancellationToken.None);
                if (generation != _generation)
                {
                    return;
                }

                item.Items.Clear();
                foreach (var table in tables)
                {
                    var detail = table.IsView ? "view" : table.Rows is { } rows ? "~" + rows.ToString("N0", CultureInfo.GetCultureInfo("pt-BR")) : null;
                    var child = Node(table.IsView ? SymbolRegular.Eye20 : SymbolRegular.Table20, dialect.ShortName(table.Name), detail);
                    child.Tag = new TableNode(database.Name, table.Name, table.IsView);
                    child.ToolTip = string.IsNullOrWhiteSpace(table.Comment) ? null : table.Comment;
                    child.Items.Add(Placeholder());
                    child.Expanded += OnExpand;
                    child.MouseDoubleClick += OnTableDoubleClick;
                    var name = dialect.Table(database.Name, table.Name);
                    var (space, tableName, isView) = (database.Name, table.Name, table.IsView);
                    child.ContextMenu = Menu(
                        ("Ver dados (200 primeiras linhas)", () => _service?.Show(tab, dialect.SelectTop(name, 200))),
                        ("Contar linhas", () => _service?.Show(tab, $"SELECT COUNT(*) AS linhas FROM {name}")),
                        ("Ver o comando de criação", () => ShowDefinition(tab, space, tableName, isView)),
                        ("Escrever SELECT no editor", () => _service?.Insert(tab, $"SELECT * FROM {name} WHERE ;", false)),
                        ("Copiar nome", () => Copy(dialect.ShortName(tableName))));
                    item.Items.Add(child);
                }

                if (tables.Count == 0)
                {
                    item.Items.Add(Note("sem tabelas"));
                }

                ApplyFilter();
            }
            else if (item.Tag is TableNode table)
            {
                var columns = await client.ColumnsAsync(table.Database, table.Name, CancellationToken.None);
                var indexes = table.IsView ? [] : await client.IndexesAsync(table.Database, table.Name, CancellationToken.None);
                if (generation != _generation)
                {
                    return;
                }

                item.Items.Clear();
                foreach (var column in columns)
                {
                    var symbol = column.Key == "PRI" ? SymbolRegular.Key20 : SymbolRegular.Column20;
                    var detail = column.Type + (column.Nullable ? "" : " not null") + (column.Extra.Length > 0 ? " " + column.Extra : "");
                    var child = Node(symbol, column.Name, detail);
                    child.ToolTip = $"{column.Name}  {detail}" + (column.Default is { } value ? $"\npadrão: {value}" : "") + (column.Comment.Length > 0 ? "\n" + column.Comment : "");
                    child.ContextMenu = Menu(("Copiar nome", () => Copy(column.Name)));
                    item.Items.Add(child);
                }

                foreach (var index in indexes)
                {
                    item.Items.Add(Node(SymbolRegular.ArrowSort20, index.Name, (index.Unique ? "único: " : "índice: ") + index.Columns));
                }
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log.Error("Banco: expandir estrutura", ex);
            var dialect = tab.Dialect;
            placeholder.Header = ex is not System.Data.Common.DbException failure ? "Erro: " + ex.Message
                : item.Tag is UsersNode && dialect.Forbidden(failure) ? "Este usuário não tem permissão para listar as contas."
                : dialect.Describe(failure);
        }
    }

    private void OnTableDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is TreeViewItem { Tag: TableNode table } item && _tab is { } tab && IsOwnHeader(item, e.OriginalSource as DependencyObject))
        {
            e.Handled = true;
            _service?.Show(tab, tab.Dialect.SelectTop(tab.Dialect.Table(table.Database, table.Name), 200));
        }
    }

    /// <summary>O duplo clique foi no próprio item, não num filho dele (o evento sobe pela árvore).</summary>
    private static bool IsOwnHeader(TreeViewItem item, DependencyObject? source)
    {
        while (source is not null and not TreeViewItem)
        {
            source = source is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(source) : LogicalTreeHelper.GetParent(source);
        }

        return ReferenceEquals(source, item);
    }

    private void OnRefresh(object sender, RoutedEventArgs e)
    {
        if (_service is not null)
        {
            Show(_service, _tab, force: true);
        }
    }

    private void OnFilterChanged(object sender, TextChangedEventArgs e) => ApplyFilter();

    private void ApplyFilter()
    {
        var filter = FilterBox.Text.Trim();
        foreach (var group in Tree.Items.OfType<TreeViewItem>())
        {
            foreach (var database in group.Items.OfType<TreeViewItem>())
            {
                foreach (var table in database.Items.OfType<TreeViewItem>())
                {
                    if (table.Tag is TableNode node)
                    {
                        table.Visibility = filter.Length == 0 || node.Name.Contains(filter, StringComparison.OrdinalIgnoreCase) ? Visibility.Visible : Visibility.Collapsed;
                    }
                }
            }
        }
    }

    private TreeViewItem DatabaseItem(DbTab tab, DbDialect dialect, string database, string? current)
    {
        var item = Node(SymbolRegular.Database20, database, null, bold: database == current);
        item.Tag = new DatabaseNode(database);
        item.Items.Add(Placeholder());
        item.Expanded += OnExpand;
        var menu = new List<(string Header, Action Run)>();
        if (dialect.UseSql(database) is { } use)
        {
            menu.Add(($"Usar este {dialect.Space}", () => _service?.Insert(tab, use + ";", true)));
        }

        if (dialect.Engine == DbEngine.MySql)
        {
            menu.Add(("Tamanho das tabelas", () => _service?.Show(tab,
                "SELECT TABLE_NAME AS tabela, ENGINE AS motor, TABLE_ROWS AS linhas_aprox, ROUND(DATA_LENGTH / 1048576, 1) AS dados_mb, ROUND(INDEX_LENGTH / 1048576, 1) AS indices_mb " +
                $"FROM information_schema.TABLES WHERE TABLE_SCHEMA = {dialect.Literal(database)} AND TABLE_TYPE = 'BASE TABLE' ORDER BY DATA_LENGTH + INDEX_LENGTH DESC")));
        }

        menu.Add(("Copiar nome", () => Copy(database)));
        item.ContextMenu = Menu([.. menu]);
        if (database == current)
        {
            item.IsExpanded = true;
        }

        return item;
    }

    /// <summary>Escreve no editor (sem executar) o comando que recria a tabela ou a view.</summary>
    private async void ShowDefinition(DbTab tab, string space, string table, bool view)
    {
        if (_service is null)
        {
            return;
        }

        try
        {
            var client = await _service.ReadOnlyAsync(tab, CancellationToken.None);
            var definition = (await client.DefinitionAsync(space, table, view, CancellationToken.None)).Trim();
            if (definition.Length > 0)
            {
                _service.Insert(tab, definition.EndsWith(';') ? definition : definition + ";", false);
            }
        }
        catch (Exception ex) when (ex is System.Data.Common.DbException or System.IO.IOException or InvalidOperationException)
        {
            Log.Error("Banco: ler o comando de criação", ex);
        }
    }

    private static SymbolRegular Icon(string name) => name switch
    {
        "sessions" => SymbolRegular.Pulse20,
        "lock" => SymbolRegular.LockClosed20,
        "size" => SymbolRegular.DataPie20,
        "table" => SymbolRegular.Table20,
        "key" => SymbolRegular.Key20,
        "options" => SymbolRegular.Options20,
        "gauge" => SymbolRegular.Gauge20,
        "settings" => SymbolRegular.Settings20,
        "font" => SymbolRegular.TextFont20,
        "sort" => SymbolRegular.TextSortAscending20,
        "puzzle" => SymbolRegular.PuzzlePiece20,
        "database" => SymbolRegular.Database20,
        _ => SymbolRegular.Info20,
    };

    /// <summary>Um grupo da raiz (Bancos de dados, Usuários...).</summary>
    private TreeViewItem Group(SymbolRegular symbol, string name, string? detail)
    {
        var item = Node(symbol, name, detail);
        if (item.Header is StackPanel { Children: [SymbolIcon icon, TextBlock text] })
        {
            icon.SetResourceReference(ForegroundProperty, "RdAccent");
            text.FontWeight = FontWeights.SemiBold;
        }

        item.Margin = new Thickness(0, 2, 0, 2);
        return item;
    }

    /// <summary>Um item que, com dois cliques, roda uma consulta e mostra o resultado na grade, sem mexer no script.</summary>
    private TreeViewItem Shortcut(DbTab tab, SymbolRegular symbol, string name, string detail, string sql)
    {
        var item = Node(symbol, name, detail);
        item.Tag = new ActionNode(sql);
        item.ToolTip = "Dois cliques mostram o resultado na grade.";
        item.MouseDoubleClick += (_, e) =>
        {
            e.Handled = true;
            _service?.Show(tab, sql);
        };
        item.ContextMenu = Menu(
            ("Mostrar na grade", () => _service?.Show(tab, sql)),
            ("Escrever a consulta no editor", () => _service?.Insert(tab, sql + ";", false)));
        return item;
    }

    private void Empty(string? text)
    {
        EmptyText.Text = text ?? "";
        EmptyText.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
        Tree.Visibility = string.IsNullOrEmpty(text) ? Visibility.Visible : Visibility.Collapsed;
    }

    private TreeViewItem Node(SymbolRegular symbol, string name, string? detail, bool bold = false)
    {
        var text = new TextBlock { VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        text.Inlines.Add(new Run(name) { FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal });
        if (!string.IsNullOrEmpty(detail))
        {
            var dim = new Run("   " + detail) { FontSize = 11 };
            dim.SetResourceReference(TextElement.ForegroundProperty, "RdTextDim");
            text.Inlines.Add(dim);
        }

        var icon = new SymbolIcon { Symbol = symbol, FontSize = 15, Margin = new Thickness(0, 0, 6, 0) };
        if (bold)
        {
            icon.SetResourceReference(ForegroundProperty, "RdAccent");
        }

        var header = new StackPanel { Orientation = Orientation.Horizontal };
        header.Children.Add(icon);
        header.Children.Add(text);
        var item = new TreeViewItem { Header = header };
        System.Windows.Automation.AutomationProperties.SetName(item, name);
        return item;
    }

    private static TreeViewItem Placeholder() => new() { Header = "Carregando...", IsEnabled = false };

    private static TreeViewItem Note(string text) => new() { Header = text, IsEnabled = false, Tag = "note" };

    private static ContextMenu Menu(params (string Header, Action Run)[] items)
    {
        var menu = new ContextMenu();
        foreach (var (header, run) in items)
        {
            var item = new MenuItem { Header = header };
            item.Click += (_, _) => run();
            menu.Items.Add(item);
        }

        return menu;
    }

    private static void Copy(string text)
    {
        try
        {
            Clipboard.SetText(text);
        }
        catch (System.Runtime.InteropServices.COMException)
        {
            // área de transferência ocupada por outro programa
        }
    }

    private sealed record DatabaseNode(string Name);

    private sealed record UsersNode;

    private sealed record ActionNode(string Sql);

    private sealed record TableNode(string Database, string Name, bool IsView);
}
