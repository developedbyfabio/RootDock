using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace RootDock.App.Services;

/// <summary>
/// Seleção por área, como no Explorador de Arquivos: segurar o botão num espaço vazio e arrastar
/// desenha um retângulo, e tudo o que ele toca fica selecionado. Serve para qualquer lista ou
/// árvore: quem usa diz quais linhas estão na tela (e onde) e recebe o conjunto selecionado.
/// O começo do retângulo fica preso ao conteúdo: rolar a lista durante o arraste estica o
/// retângulo, e encostar o mouse na borda de cima ou de baixo rola sozinho.
/// </summary>
internal sealed class MarqueeSelection
{
    private readonly FrameworkElement _host;
    private readonly Func<ScrollViewer?> _scroller;
    private readonly Func<IEnumerable<(object Item, Rect Bounds)>> _rows;
    private readonly Action<IReadOnlyCollection<object>> _apply;
    private readonly bool _scrollsByItem;
    private readonly HashSet<object> _hits = [];
    private readonly DispatcherTimer _autoScroll;

    private bool _armed;
    private Point _start;
    private double _startOffset;
    private double _rowHeight;
    private ScrollViewer? _watched;
    private UIElement? _capture;
    private Box? _box;

    /// <param name="host">Lista ou árvore: recebe o mouse durante o arraste e o desenho do retângulo.</param>
    /// <param name="scroller">A rolagem da lista.</param>
    /// <param name="rows">Linhas que existem na tela agora, com a posição de cada uma dentro de <paramref name="host"/>.</param>
    /// <param name="apply">Chamado com o conjunto tocado pelo retângulo, a cada mudança.</param>
    /// <param name="scrollsByItem">A lista rola de item em item (a posição da rolagem é contada em itens, não em pixels).</param>
    public MarqueeSelection(FrameworkElement host, Func<ScrollViewer?> scroller, Func<IEnumerable<(object Item, Rect Bounds)>> rows,
        Action<IReadOnlyCollection<object>> apply, bool scrollsByItem)
    {
        _host = host;
        _scroller = scroller;
        _rows = rows;
        _apply = apply;
        _scrollsByItem = scrollsByItem;
        _autoScroll = new DispatcherTimer(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(40) };
        _autoScroll.Tick += (_, _) => AutoScroll();
    }

    /// <summary>O retângulo está na tela (o arraste passou da distância mínima).</summary>
    public bool IsActive { get; private set; }

    /// <summary>
    /// O clique caiu num espaço vazio: fora de texto, ícone ou botão. O texto conta só até onde as
    /// letras vão, não a largura inteira da coluna.
    /// </summary>
    public static bool IsBlank(MouseButtonEventArgs e)
    {
        for (var current = e.OriginalSource as DependencyObject; current is not null; current = Parent(current))
        {
            switch (current)
            {
                case TextBlock text:
                    // Só as letras contam; o resto da largura da coluna é espaço vazio.
                    var letters = text.DesiredSize.Width - text.Margin.Left - text.Margin.Right;
                    var x = e.GetPosition(text).X;
                    return text.TextAlignment == TextAlignment.Right ? x < text.ActualWidth - letters : x > letters;
                case Shape or Image or System.Windows.Controls.Primitives.ButtonBase or System.Windows.Controls.Primitives.ScrollBar
                    or System.Windows.Controls.Primitives.Thumb:
                    return false;
                case Run or ContentElement:
                    return false;
                case ItemsControl or ScrollViewer:
                    return true;
            }
        }

        return true;
    }

    private static DependencyObject? Parent(DependencyObject child) =>
        child is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(child) : LogicalTreeHelper.GetParent(child);

    /// <summary>Elementos de um tipo que existem agora por baixo de <paramref name="root"/> (só os visíveis).</summary>
    public static IEnumerable<T> Descendants<T>(DependencyObject root)
        where T : DependencyObject
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is UIElement { IsVisible: false })
            {
                continue;
            }

            if (child is T match)
            {
                yield return match;
            }

            foreach (var inner in Descendants<T>(child))
            {
                yield return inner;
            }
        }
    }

    /// <summary>Posição de uma linha dentro da lista.</summary>
    public static Rect BoundsIn(FrameworkElement row, Visual host) =>
        row.TransformToAncestor(host).TransformBounds(new Rect(row.RenderSize));

    /// <summary>Botão desceu num espaço vazio: se o mouse andar, vira retângulo.</summary>
    public void Arm(MouseButtonEventArgs e)
    {
        Finish();
        _armed = true;
        _start = e.GetPosition(_host);
    }

    public void Disarm() => _armed = false;

    /// <summary>Movimento do mouse. Devolve true enquanto o retângulo está ativo.</summary>
    public bool Move(MouseEventArgs e, Action? starting = null)
    {
        if (IsActive)
        {
            Update();
            return true;
        }

        if (!_armed || e.LeftButton != MouseButtonState.Pressed)
        {
            _armed = false;
            return false;
        }

        var delta = e.GetPosition(_host) - _start;
        if (Math.Abs(delta.X) < SystemParameters.MinimumHorizontalDragDistance && Math.Abs(delta.Y) < SystemParameters.MinimumVerticalDragDistance)
        {
            return false;
        }

        _armed = false;
        if (AdornerLayer.GetAdornerLayer(_host) is not { } layer)
        {
            return false;
        }

        starting?.Invoke();
        _hits.Clear();
        _rowHeight = _rows().Select(r => r.Bounds.Height).FirstOrDefault(h => h > 0);
        _startOffset = PixelOffset();
        _box = new Box(_host);
        layer.Add(_box);
        _watched = _scroller();
        if (_watched is not null)
        {
            _watched.ScrollChanged += OnScrollChanged;
        }

        IsActive = true;
        // O mouse fica preso num elemento acima da lista: as linhas não reagem ao passar por cima e
        // a lista não aplica a seleção por arraste dela (a do ListBox brigaria com o retângulo).
        _capture = VisualTreeHelper.GetParent(_host) as UIElement ?? _host;
        Mouse.Capture(_capture, CaptureMode.Element);
        if (!ReferenceEquals(Mouse.Captured, _capture))
        {
            Finish();
            return false;
        }

        _capture.MouseMove += OnCaptureMove;
        _capture.MouseLeftButtonUp += OnCaptureUp;
        _capture.LostMouseCapture += OnCaptureLost;
        _autoScroll.Start();
        Update();
        return true;
    }

    private void OnCaptureMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed)
        {
            Finish(); // o botão subiu fora da janela
            return;
        }

        Update();
        e.Handled = true;
    }

    private void OnCaptureUp(object sender, MouseButtonEventArgs e)
    {
        Finish();
        e.Handled = true;
    }

    private void OnCaptureLost(object sender, MouseEventArgs e)
    {
        if (!ReferenceEquals(Mouse.Captured, _capture))
        {
            Finish();
        }
    }

    /// <summary>Botão subiu. Devolve true se havia um retângulo (o clique não deve valer como clique).</summary>
    public bool Release()
    {
        _armed = false;
        if (!IsActive)
        {
            return false;
        }

        Finish();
        return true;
    }

    private void Finish()
    {
        _armed = false;
        if (!IsActive)
        {
            return;
        }

        IsActive = false;
        _autoScroll.Stop();
        if (_watched is not null)
        {
            _watched.ScrollChanged -= OnScrollChanged;
            _watched = null;
        }

        if (_box is not null)
        {
            (AdornerLayer.GetAdornerLayer(_host) ?? _box.Parent as AdornerLayer)?.Remove(_box);
            _box = null;
        }

        if (_capture is { } capture)
        {
            _capture = null;
            capture.MouseMove -= OnCaptureMove;
            capture.MouseLeftButtonUp -= OnCaptureUp;
            capture.LostMouseCapture -= OnCaptureLost;
            if (ReferenceEquals(Mouse.Captured, capture))
            {
                Mouse.Capture(null);
            }
        }
    }

    private void OnScrollChanged(object sender, ScrollChangedEventArgs e) => Update();

    private double PixelOffset() =>
        _scroller() is { } scroller ? scroller.VerticalOffset * (_scrollsByItem ? _rowHeight : 1) : 0;

    private void Update()
    {
        if (!IsActive || _box is null)
        {
            return;
        }

        // O começo acompanha o conteúdo; o fim é onde o mouse está.
        var current = Mouse.GetPosition(_host);
        var anchor = new Point(_start.X, _start.Y + _startOffset - PixelOffset());
        var area = new Rect(anchor, current);

        var changed = false;
        foreach (var (item, bounds) in _rows())
        {
            changed |= area.IntersectsWith(bounds) ? _hits.Add(item) : _hits.Remove(item);
        }

        if (changed)
        {
            _apply(_hits);
        }

        var visible = Rect.Intersect(area, new Rect(_host.RenderSize));
        _box.Show(visible.IsEmpty ? default : visible);
    }

    private void AutoScroll()
    {
        if (!IsActive || _scroller() is not { ScrollableHeight: > 0 } scroller)
        {
            return;
        }

        var y = Mouse.GetPosition(_host).Y;
        var beyond = y < 0 ? y : y > _host.ActualHeight ? y - _host.ActualHeight : 0;
        if (beyond == 0)
        {
            return;
        }

        // Quanto mais longe da borda, mais rápido.
        var pixels = Math.Sign(beyond) * Math.Clamp(Math.Abs(beyond) / 2, 6, 60);
        var step = _scrollsByItem ? Math.Sign(beyond) * Math.Max(1, Math.Round(Math.Abs(pixels) / Math.Max(1, _rowHeight))) : pixels;
        scroller.ScrollToVerticalOffset(Math.Clamp(scroller.VerticalOffset + step, 0, scroller.ScrollableHeight));
        // A posição nova só existe depois do arranjo: o retângulo é refeito no evento de rolagem.
    }

    /// <summary>O retângulo desenhado por cima da lista.</summary>
    private sealed class Box : Adorner
    {
        private Rect _rect;

        public Box(UIElement host) : base(host)
        {
            IsHitTestVisible = false;
        }

        public void Show(Rect rect)
        {
            _rect = rect;
            InvalidateVisual();
        }

        protected override void OnRender(DrawingContext drawing)
        {
            if (_rect.Width < 1 && _rect.Height < 1)
            {
                return;
            }

            var accent = (TryFindResource("RdAccent") as SolidColorBrush)?.Color ?? Color.FromRgb(0x7A, 0xA2, 0xF7);
            var fill = new SolidColorBrush(Color.FromArgb(0x33, accent.R, accent.G, accent.B));
            var pen = new Pen(new SolidColorBrush(Color.FromArgb(0xCC, accent.R, accent.G, accent.B)), 1);
            fill.Freeze();
            pen.Freeze();
            // Meio pixel para dentro: a borda de 1 px sai nítida.
            var r = new Rect(Math.Round(_rect.X) + 0.5, Math.Round(_rect.Y) + 0.5, Math.Max(0, Math.Round(_rect.Width) - 1), Math.Max(0, Math.Round(_rect.Height) - 1));
            drawing.DrawRectangle(fill, pen, r);
        }
    }
}
