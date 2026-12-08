using RootDock.Core.Sessions;

namespace RootDock.Core.Tests;

public class SessionOrderTests
{
    private static SessionEntry S(string name, string folder = "") => new() { Name = name, Host = "h", FolderPath = folder };

    private static string Names(SessionDocument doc, string folder) =>
        string.Join(",", doc.Sessions.Where(s => s.FolderPath == folder).Select(s => s.Name));

    private static string Level(SessionDocument doc, string parent) =>
        string.Join(",", doc.Folders.Where(f => FolderPaths.Parent(f) == parent).Select(FolderPaths.LeafName));

    [Fact]
    public void LigarAOrdemManualGuardaAOrdemAlfabeticaQueEstavaNaTela()
    {
        var doc = new SessionDocument { Folders = ["Zeta"], Sessions = [S("c", "Alfa/Sub"), S("a"), S("B")] };

        SessionOrganizer.EnsureManualOrder(doc);

        Assert.True(doc.ManualOrder);
        Assert.Equal(["a", "B", "c"], doc.Sessions.Select(s => s.Name));
        Assert.Equal(["Alfa", "Alfa/Sub", "Zeta"], doc.Folders); // inclui as pastas que só existiam por causa de sessões
    }

    [Theory]
    [InlineData("c", "a", false, "c,a,b")]
    [InlineData("a", "c", true, "b,c,a")]
    [InlineData("a", "b", true, "b,a,c")]
    [InlineData("c", "b", false, "a,c,b")]
    public void ReordenaSessaoDentroDaPasta(string moved, string anchor, bool after, string expected)
    {
        var doc = new SessionDocument { Sessions = [S("b", "P"), S("x"), S("a", "P"), S("c", "P")] };
        Guid Id(string name) => doc.Sessions.First(s => s.Name == name).Id;

        Assert.True(SessionOrganizer.PlaceSessions(doc, [Id(moved)], "P", Id(anchor), after));

        Assert.Equal(expected, Names(doc, "P"));
        Assert.Equal("x", Names(doc, "")); // as outras pastas não mudam
    }

    [Fact]
    public void SoltarNoMesmoLugarNaoMudaNadaNemLigaAOrdemManual()
    {
        var doc = new SessionDocument { Sessions = [S("b"), S("a")] };
        var a = doc.Sessions[1].Id;
        var b = doc.Sessions[0].Id;

        Assert.False(SessionOrganizer.PlaceSessions(doc, [a], "", b, after: false)); // "a" já vem antes de "b"
        Assert.False(SessionOrganizer.PlaceSessions(doc, [a], "", a, after: true)); // sobre ela mesma

        Assert.False(doc.ManualOrder);
        Assert.Equal(["b", "a"], doc.Sessions.Select(s => s.Name));
    }

    [Fact]
    public void MoveParaOutraPastaJaNaPosicaoEscolhida()
    {
        var doc = new SessionDocument { Sessions = [S("a", "P"), S("b", "P"), S("solta")] };
        var solta = doc.Sessions[2];

        Assert.True(SessionOrganizer.PlaceSessions(doc, [solta.Id], "P", doc.Sessions[1].Id, after: false));

        Assert.Equal("P", solta.FolderPath);
        Assert.Equal("a,solta,b", Names(doc, "P"));
    }

    [Fact]
    public void VariasSessoesEntramJuntasNaOrdemEmQueEstavam()
    {
        var doc = new SessionDocument { Sessions = [S("a"), S("b"), S("c"), S("d"), S("e")] };
        Guid Id(string name) => doc.Sessions.First(s => s.Name == name).Id;

        // Soltar sobre uma das arrastadas vale o lugar onde ela estava.
        Assert.True(SessionOrganizer.PlaceSessions(doc, [Id("e"), Id("b")], "", Id("a"), after: false));
        Assert.Equal("b,e,a,c,d", Names(doc, ""));

        Assert.True(SessionOrganizer.PlaceSessions(doc, [Id("b"), Id("e")], "", null, after: false)); // sem âncora: fim
        Assert.Equal("a,c,d,b,e", Names(doc, ""));
    }

    [Fact]
    public void ReordenaPastasNoMesmoNivel()
    {
        var doc = new SessionDocument { Folders = ["A", "B", "C", "B/Sub"], Sessions = [S("s", "B/Sub")] };

        Assert.Equal("C", SessionOrganizer.PlaceFolder(doc, "C", "", "A", after: false));
        Assert.Equal("C,A,B", Level(doc, ""));

        Assert.Equal("C", SessionOrganizer.PlaceFolder(doc, "C", "", "B", after: true));
        Assert.Equal("A,B,C", Level(doc, ""));
        Assert.Equal("B/Sub", doc.Sessions[0].FolderPath);

        Assert.Null(SessionOrganizer.PlaceFolder(doc, "C", "", "B", after: true)); // já está ali
        Assert.Null(SessionOrganizer.PlaceFolder(doc, "B", "", "B", after: false)); // sobre ela mesma
    }

    [Fact]
    public void MovePastaParaOutroNivelNaPosicaoEscolhida()
    {
        var doc = new SessionDocument { Folders = ["A", "A/X", "A/Y", "Z"], Sessions = [S("s", "Z")] };

        Assert.Equal("A/Z", SessionOrganizer.PlaceFolder(doc, "Z", "A", "A/Y", after: false));

        Assert.Equal("X,Z,Y", Level(doc, "A"));
        Assert.Equal("A/Z", doc.Sessions[0].FolderPath);
        Assert.Null(SessionOrganizer.PlaceFolder(doc, "A", "A/X", "A/X/W", after: false)); // dentro dela mesma
    }

    [Fact]
    public void DesfazerVoltaAOrdemEODesligaAOrdemManual()
    {
        var doc = new SessionDocument { Folders = ["B", "A"], Sessions = [S("b"), S("a"), S("c")] };
        var before = SessionOrganizer.Capture(doc);

        SessionOrganizer.PlaceSessions(doc, [doc.Sessions[2].Id], "", null, after: false);
        SessionOrganizer.PlaceSessions(doc, [doc.Sessions.First(s => s.Name == "c").Id], "", doc.Sessions.First(s => s.Name == "a").Id, after: false);
        Assert.True(doc.ManualOrder);
        doc.Sessions.Add(S("nova"));

        SessionOrganizer.Restore(doc, before);

        Assert.False(doc.ManualOrder);
        Assert.Equal(["B", "A"], doc.Folders);
        Assert.Equal(["b", "a", "c", "nova"], doc.Sessions.Select(s => s.Name));
    }

    [Fact]
    public void ComOrdemManualQuemChegaNumaPastaEntraNoFim()
    {
        var doc = new SessionDocument { Folders = ["P", "Q"], Sessions = [S("z"), S("a", "P"), S("m", "P")] };
        SessionOrganizer.EnsureManualOrder(doc);

        Assert.True(SessionOrganizer.MoveSession(doc, doc.Sessions.First(s => s.Name == "a").Id, ""));
        Assert.Equal("z,a", Names(doc, ""));

        Assert.Equal("P/Q", SessionOrganizer.MoveFolder(doc, "Q", "P"));
        Assert.Equal("Q", Level(doc, "P"));
    }

    [Fact]
    public void OrdenarPorNomeArrumaSoAquelaPasta()
    {
        var doc = new SessionDocument { Folders = ["P", "P/b", "P/a"], Sessions = [S("2", "P"), S("z"), S("1", "P"), S("y")] };
        Assert.False(SessionOrganizer.SortByName(doc, "P")); // sem ordem manual já é alfabético

        doc.ManualOrder = true;
        Assert.True(SessionOrganizer.SortByName(doc, "P"));

        Assert.Equal("1,2", Names(doc, "P"));
        Assert.Equal("a,b", Level(doc, "P"));
        Assert.Equal("z,y", Names(doc, "")); // a raiz fica como o usuário deixou
        Assert.False(SessionOrganizer.SortByName(doc, "P"));
    }
}
