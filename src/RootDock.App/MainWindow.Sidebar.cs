using System.Windows;

namespace RootDock.App;

/// <summary>
/// Recolher a barra lateral (Sessões | Arquivos) para o terminal ocupar a largura toda. Recolhida,
/// ela some por inteiro, junto com o divisor. O botão que recolhe e mostra fica sempre no começo
/// da barra de ferramentas, e a barra volta na largura em que estava. O estado é lembrado entre
/// uma abertura e outra do programa.
/// </summary>
public partial class MainWindow
{
    private const double SidebarMinWidth = 180;

    /// <summary>Largura a devolver ao expandir (a coluna fica com zero enquanto recolhida).</summary>
    private double _sidebarExpandedWidth = 280;

    private bool IsSidebarCollapsed => SidebarPanel.Visibility != Visibility.Visible;

    private void OnToggleSidebar(object sender, RoutedEventArgs e) => SetSidebarCollapsed(!IsSidebarCollapsed);

    private void SetSidebarCollapsed(bool collapsed, bool save = true)
    {
        if (collapsed == IsSidebarCollapsed)
        {
            return;
        }

        if (collapsed)
        {
            // A largura "de verdade" é a de antes de um alargamento temporário do painel de arquivos.
            var current = SidebarColumn.ActualWidth > 0 ? SidebarColumn.ActualWidth : SidebarColumn.Width.Value;
            _sidebarExpandedWidth = _sidebarBeforeDetails ?? current;
            _sidebarBeforeDetails = null;

            var hadFocus = SidebarPanel.IsKeyboardFocusWithin;
            SidebarPanel.Visibility = Visibility.Collapsed;
            SidebarSplitter.Visibility = Visibility.Collapsed;
            SidebarColumn.MinWidth = 0;
            SidebarColumn.Width = new GridLength(0);
            if (hadFocus)
            {
                _workspace.FocusTerminal(); // o foco não pode ficar num controle que sumiu
            }
        }
        else
        {
            SidebarColumn.MinWidth = SidebarMinWidth;
            SidebarColumn.Width = new GridLength(Math.Clamp(_sidebarExpandedWidth, SidebarMinWidth, SidebarColumn.MaxWidth));
            SidebarPanel.Visibility = Visibility.Visible;
            SidebarSplitter.Visibility = Visibility.Visible;
        }

        // O mesmo botão, no mesmo lugar: o ícone e a dica dizem o que o clique faz agora.
        SidebarToggleButton.Icon = new Wpf.Ui.Controls.SymbolIcon(collapsed ? Wpf.Ui.Controls.SymbolRegular.PanelLeftExpand20 : Wpf.Ui.Controls.SymbolRegular.PanelLeftContract20);
        var label = collapsed ? "Mostrar a barra lateral" : "Recolher a barra lateral";
        SidebarToggleButton.ToolTip = label + (collapsed ? ": sessões e arquivos" : "") + " (Ctrl+Shift+B)";
        System.Windows.Automation.AutomationProperties.SetName(SidebarToggleButton, label);

        // O espaço mudou: depois do novo arranjo, o assistente volta a caber (ou a ocupar o que escolheram).
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, FitAssistantWidth);

        _settings.SidebarCollapsed = collapsed;
        if (save)
        {
            SaveSettings();
        }
    }

    /// <summary>Largura da barra lateral para guardar nas preferências (a de expandida, mesmo estando recolhida).</summary>
    private double SidebarWidthToRemember() =>
        IsSidebarCollapsed ? _sidebarExpandedWidth : _sidebarBeforeDetails ?? SidebarColumn.ActualWidth;

    // ------------------------------------------------------------------ recolher/expandir todas as pastas

    private bool _togglingAllFolders;

    // Setas que se encontram (recolher) e setas que se afastam (expandir).
    private static readonly System.Windows.Media.Geometry CollapseAllIcon = System.Windows.Media.Geometry.Parse("M4,2.5 L8,6.5 L12,2.5 M4,13.5 L8,9.5 L12,13.5");
    private static readonly System.Windows.Media.Geometry ExpandAllIcon = System.Windows.Media.Geometry.Parse("M4,6.5 L8,2.5 L12,6.5 M4,9.5 L8,13.5 L12,9.5");

    private static IEnumerable<ViewModels.FolderNode> AllFolders(IEnumerable<ViewModels.TreeNode> nodes)
    {
        foreach (var node in nodes)
        {
            if (node is ViewModels.FolderNode folder)
            {
                yield return folder;
            }

            foreach (var inner in AllFolders(node.Children))
            {
                yield return inner;
            }
        }
    }

    /// <summary>Com alguma pasta aberta, o clique recolhe todas; com todas recolhidas, abre todas.</summary>
    private void OnToggleAllFolders(object sender, RoutedEventArgs e)
    {
        var folders = AllFolders(TreeNodes()).ToList();
        if (folders.Count == 0)
        {
            return;
        }

        var expand = !folders.Any(f => f.IsExpanded);
        _togglingAllFolders = true;
        try
        {
            foreach (var folder in folders)
            {
                folder.IsExpanded = expand;
            }
        }
        finally
        {
            _togglingAllFolders = false;
        }

        // Durante uma busca as pastas ficam abertas só para mostrar o resultado: nada é guardado.
        if (string.IsNullOrWhiteSpace(SearchBox.Text))
        {
            _settings.CollapsedFolders = _sessions.CollapsedFolders.ToList();
            SaveSettings();
        }

        UpdateFoldersToggle();
    }

    /// <summary>O mesmo botão, no mesmo lugar: o ícone e a dica dizem o que o clique faz agora.</summary>
    private void UpdateFoldersToggle()
    {
        var folders = AllFolders(TreeNodes()).ToList();
        var collapse = folders.Any(f => f.IsExpanded);
        FoldersToggleButton.IsEnabled = folders.Count > 0;
        FoldersToggleIcon.Data = collapse ? CollapseAllIcon : ExpandAllIcon;
        var label = collapse ? "Recolher todas as pastas" : "Expandir todas as pastas";
        FoldersToggleButton.ToolTip = label;
        System.Windows.Automation.AutomationProperties.SetName(FoldersToggleButton, label);
    }
}
