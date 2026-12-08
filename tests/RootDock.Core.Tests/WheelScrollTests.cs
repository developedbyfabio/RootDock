using RootDock.Core.Input;

namespace RootDock.Core.Tests;

public class WheelScrollTests
{
    [Theory]
    [InlineData(120, false)]
    [InlineData(-120, false)]
    [InlineData(240, false)]
    [InlineData(0, false)]
    [InlineData(7, true)]
    [InlineData(-30, true)]
    [InlineData(150, true)]
    public void SoMensagemQuebradaEhRolagemFina(int delta, bool expected) =>
        Assert.Equal(expected, WheelScroll.IsPrecise(delta));

    [Fact]
    public void PorPixelAndaNaProporcaoDoGesto()
    {
        var (move, pending) = WheelScroll.Step(0, 30, 48, wholeUnits: false);
        Assert.Equal(12, move, 6);
        Assert.Equal(0, pending);
        Assert.Equal(-48, WheelScroll.Step(0, -120, 48, false).Move, 6);
    }

    [Fact]
    public void PorItemSoAndaQuandoCompletaUmItem()
    {
        // 10/120 de 3 linhas = 0,25 item por mensagem: anda 1 item a cada 4 mensagens.
        double pending = 0, moved = 0;
        var steps = new List<double>();
        for (var i = 0; i < 12; i++)
        {
            var (move, rest) = WheelScroll.Step(pending, -10, 3, wholeUnits: true);
            pending = rest;
            moved += move;
            steps.Add(move);
        }

        Assert.Equal(-3, moved, 6);
        Assert.All(steps, s => Assert.True(s is 0 or -1));
    }

    [Fact]
    public void UmGestoInteiroSomaOMesmoQueUmCliqueDoMouse()
    {
        // 120 repartido em pedaços desiguais dá as mesmas 3 linhas de um clique da roda.
        double pending = 0, moved = 0;
        foreach (var delta in new[] { 7, 13, 25, 40, 20, 10, 5 })
        {
            var (move, rest) = WheelScroll.Step(pending, delta, 3, true);
            pending = rest;
            moved += move;
        }

        Assert.Equal(3, moved + pending, 6);
        Assert.Equal(3, moved, 6);
    }

    [Fact]
    public void MudarDeDirecaoDescartaOResto()
    {
        var (_, pending) = WheelScroll.Step(0, -30, 3, true); // -0,75 guardado
        var (move, rest) = WheelScroll.Step(pending, 20, 3, true); // +0,5: não soma com o resto antigo
        Assert.Equal(0, move);
        Assert.Equal(0.5, rest, 6);
    }
}
