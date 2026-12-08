using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using RootDock.Core.Input;

namespace RootDock.App.Services;

/// <summary>
/// Rolagem proporcional para touchpad em todas as listas do programa (sessões, arquivos, diálogos).
/// O ScrollViewer do WPF ignora o tamanho do movimento: qualquer mensagem da roda vale um clique
/// inteiro (3 linhas). O touchpad de precisão manda muitas mensagens pequenas por gesto, então a
/// lista corria várias vezes mais do que o dedo. Aqui essas mensagens pequenas andam só a sua
/// parte; o clique inteiro do mouse comum (múltiplo de 120) continua com o WPF, sem mudança.
/// </summary>
internal static class PreciseWheel
{
    // Um clique da roda no WPF: 48 px nas listas que rolam por pixel.
    private const double PixelsPerNotch = 48;

    private static WeakReference<ScrollViewer>? _last;
    private static double _pending;
    private static int _lastTime;

    public static void Register() =>
        EventManager.RegisterClassHandler(typeof(ScrollViewer), UIElement.MouseWheelEvent, new MouseWheelEventHandler(OnWheel));

    private static void OnWheel(object sender, MouseWheelEventArgs e)
    {
        if (e.Handled || !WheelScroll.IsPrecise(e.Delta) || sender is not ScrollViewer scroller)
        {
            return;
        }

        // Caixas de texto cuidam da própria rolagem: ficam como estão.
        if (scroller.TemplatedParent is System.Windows.Controls.Primitives.TextBoxBase or PasswordBox)
        {
            return;
        }

        // Shift + rolagem é das colunas (tratado por quem tem colunas); Ctrl costuma ser zoom.
        if ((Keyboard.Modifiers & (ModifierKeys.Shift | ModifierKeys.Control)) != 0)
        {
            return;
        }

        // Como o WPF: quem recebe a rolagem fica com ela, mesmo sem ter para onde rolar.
        e.Handled = true;
        if (scroller.ScrollableHeight <= 0)
        {
            return;
        }

        // Lista que rola por item (a de arquivos): a posição é contada em itens, não em pixels.
        // Reconhecida pela medida: a "altura visível" em itens é bem menor que a altura em pixels.
        var byItem = scroller.CanContentScroll && scroller.ViewportHeight > 0 && scroller.ViewportHeight * 4 < scroller.ActualHeight;
        var lines = SystemParameters.WheelScrollLines;
        var perNotch = byItem
            ? (lines > 0 ? lines : Math.Max(1, scroller.ViewportHeight - 1)) // -1 = "uma tela por clique"
            : PixelsPerNotch;

        // O resto guardado só vale dentro do mesmo gesto, na mesma lista.
        var same = _last is not null && _last.TryGetTarget(out var previous) && ReferenceEquals(previous, scroller);
        if (!same || unchecked(e.Timestamp - _lastTime) > 400)
        {
            _pending = 0;
        }

        _last = same ? _last : new WeakReference<ScrollViewer>(scroller);
        _lastTime = e.Timestamp;

        var (move, pending) = WheelScroll.Step(_pending, e.Delta, perNotch, byItem);
        _pending = pending;
        if (move != 0)
        {
            scroller.ScrollToVerticalOffset(scroller.VerticalOffset - move);
        }
    }
}
