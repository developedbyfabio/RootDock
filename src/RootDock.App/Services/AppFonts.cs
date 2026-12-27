using System.Windows;
using System.Windows.Media;

namespace RootDock.App.Services;

/// <summary>
/// A fonte de largura fixa das janelas. Em alguns computadores uma fonte aparece instalada mas o arquivo dela
/// não pode ser lido (a Cascadia que vem empacotada com o Windows Terminal, por exemplo): o WPF então lança
/// "Attempted to perform an unauthorized operation" ao desenhar qualquer texto com ela. Por isso cada fonte é
/// testada uma vez, na abertura, e só entram na lista as que desenham de verdade.
/// </summary>
public static class AppFonts
{
    /// <summary>Chave do recurso: use {DynamicResource RdMono} no XAML.</summary>
    public const string MonoKey = "RdMono";

    private static readonly string[] Candidates = ["Cascadia Mono", "Consolas", "Courier New"];
    private static readonly Dictionary<string, bool> Tested = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>A fonte de largura fixa que funciona neste computador.</summary>
    public static FontFamily Mono { get; private set; } = new("Consolas, Courier New");

    public static void Initialize(ResourceDictionary resources)
    {
        Mono = new FontFamily(Pick(Candidates, Works));
        resources[MonoKey] = Mono;
    }

    /// <summary>A fonte pedida, se ela desenha neste computador, seguida das de reserva.</summary>
    public static FontFamily WithFallback(string? preferred) =>
        string.IsNullOrWhiteSpace(preferred) || !Works(preferred) ? Mono : new FontFamily($"{preferred}, {Mono.Source}");

    /// <summary>As fontes que passam no teste, na ordem; se nenhuma passar, a de largura fixa do próprio WPF.</summary>
    public static string Pick(IEnumerable<string> candidates, Func<string, bool> works)
    {
        var usable = candidates.Where(works).ToList();
        return usable.Count > 0 ? string.Join(", ", usable) : "Global Monospace";
    }

    /// <summary>true se o WPF consegue abrir a fonte nos estilos que as janelas usam (normal, negrito, itálico).</summary>
    public static bool Works(string family)
    {
        lock (Tested)
        {
            if (!Tested.TryGetValue(family, out var works))
            {
                Tested[family] = works = Opens(family);
            }

            return works;
        }
    }

    private static bool Opens(string family)
    {
        try
        {
            var font = new FontFamily(family);
            foreach (var (style, weight) in new[]
                     {
                         (FontStyles.Normal, FontWeights.Normal), (FontStyles.Normal, FontWeights.SemiBold),
                         (FontStyles.Normal, FontWeights.Bold), (FontStyles.Italic, FontWeights.Normal),
                     })
            {
                new Typeface(font, style, weight, FontStretches.Normal).TryGetGlyphTypeface(out _);
            }

            return true;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log.Error($"Fonte \"{family}\" está instalada mas não pôde ser aberta; o RootDock vai usar outra", ex);
            return false;
        }
    }
}
