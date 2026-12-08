namespace RootDock.Core.Input;

/// <summary>
/// Conta de quanto uma lista deve andar a cada mensagem da roda do mouse.
/// Um mouse comum manda 120 por "clique" da roda. O touchpad de precisão manda dezenas de
/// mensagens pequenas (5, 12, 30...) por gesto, e o WPF trata cada uma como um clique inteiro:
/// a lista dispara. Aqui o movimento é proporcional ao valor recebido.
/// </summary>
public static class WheelScroll
{
    /// <summary>Valor de um clique inteiro da roda.</summary>
    public const int Notch = 120;

    /// <summary>Verdadeiro quando a mensagem veio de um aparelho de rolagem fina (touchpad, roda sem cliques).</summary>
    public static bool IsPrecise(int delta) => delta != 0 && delta % Notch != 0;

    /// <summary>
    /// Quanto subir (valor positivo = para cima, como o delta) e o que sobra para a próxima mensagem.
    /// <paramref name="perNotch"/> é o quanto um clique inteiro anda (pixels ou itens).
    /// Com <paramref name="wholeUnits"/> a lista só anda de item em item: a fração fica guardada em
    /// <paramref name="pending"/> até completar um item.
    /// </summary>
    public static (double Move, double Pending) Step(double pending, int delta, double perNotch, bool wholeUnits)
    {
        var amount = delta / (double)Notch * perNotch;
        if (!wholeUnits)
        {
            return (amount, 0);
        }

        // Mudou de direção: o resto guardado do sentido anterior não vale mais.
        if (pending != 0 && Math.Sign(pending) != Math.Sign(amount))
        {
            pending = 0;
        }

        var total = pending + amount;
        var whole = Math.Truncate(total);
        return (whole, total - whole);
    }
}
