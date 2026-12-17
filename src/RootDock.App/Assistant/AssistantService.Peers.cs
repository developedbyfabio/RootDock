using System.Text;
using System.Text.Json;
using RootDock.App.Database;
using RootDock.App.Terminal;
using RootDock.Core.Assistant;
using RootDock.Core.Sessions;

namespace RootDock.App.Assistant;

/// <summary>
/// Conversas ligadas: o assistente de uma aba enxerga as conversas das outras abas abertas (cada uma com o seu
/// servidor), lê o que foi dito e feito lá e pede coisas ao assistente de lá. Cada assistente continua agindo só
/// no servidor da própria aba, com as mesmas permissões e confirmações de sempre.
/// </summary>
public sealed partial class AssistantService
{
    /// <summary>Até onde um pedido pode ser repassado: pessoa → A → B → C. Depois disso ninguém repassa mais.</summary>
    private const int MaxPeerHops = 3;

    /// <summary>Quantos pedidos a outras conversas cabem numa resposta só.</summary>
    private const int MaxPeerSendsPerTurn = 8;

    private const int PeerAnswerChars = 16_000;

    private readonly Dictionary<object, string> _peerIds = [];
    private int _peerSequence;

    /// <summary>"off": cada conversa isolada. "read": uma lê a outra. "send": também manda pedidos.</summary>
    private string PeerMode => _settings.Peers is "off" or "read" ? _settings.Peers : "send";

    /// <summary>De quem veio o pedido que uma conversa está atendendo, quando não foi a pessoa.</summary>
    private sealed record PeerOrigin(Conversation From, string Name, int Hops);

    private static string PeerName(Target target) => target.Entry.Name;

    private static string PeerPlace(Target target) =>
        target.Db is { } database ? $"banco de dados {database.Dialect.Name} em {(database.Entry.DatabaseEngine == RootDock.Core.Database.DbEngine.Sqlite ? System.IO.Path.GetFileName(database.Entry.Host) : database.Entry.Host)}"
        : target.IsLocalShell ? "terminal local, neste computador"
        : $"SSH {target.Terminal!.SshUsername}@{target.Entry.Host}:{target.Entry.Port}";

    /// <summary>As abas em que o assistente age, cada uma com um identificador curto e estável (c1, c2...).</summary>
    private List<(string Id, Target Target)> PeerTargets()
    {
        var targets = _workspace.Sessions.Where(s => !s.IsDisposed && Supported(s)).Select(s => new Target(s))
            .Concat(_workspace.Db?.Tabs.Select(t => new Target(t)) ?? [])
            .ToList();
        foreach (var gone in _peerIds.Keys.Where(key => targets.All(t => !ReferenceEquals(t.Key, key))).ToList())
        {
            _peerIds.Remove(gone);
        }

        var list = new List<(string, Target)>(targets.Count);
        foreach (var target in targets)
        {
            if (!_peerIds.TryGetValue(target.Key, out var id))
            {
                _peerIds[target.Key] = id = "c" + ++_peerSequence;
            }

            list.Add((id, target));
        }

        return list;
    }

    /// <summary>O que a página mostra no botão Conversas: o modo e as abas, com quem está trabalhando ou esperando resposta.</summary>
    private object PeerState()
    {
        var shown = _shown?.Session.Key;
        return new
        {
            mode = PeerMode,
            items = PeerTargets().Select(p =>
            {
                var conversation = _conversations.GetValueOrDefault(p.Target.Key);
                return new
                {
                    id = p.Id,
                    name = PeerName(p.Target),
                    place = PeerPlace(p.Target),
                    production = !p.Target.IsLocalShell && p.Target.Entry.Environment == SessionEnvironment.Production,
                    current = ReferenceEquals(p.Target.Key, shown),
                    connected = Usable(p.Target),
                    busy = conversation?.Busy == true,
                    waiting = conversation?.Waiting == true,
                    questions = conversation?.Questions ?? 0,
                };
            }).ToList(),
        };
    }

    /// <summary>Leva a pessoa para a aba de uma conversa (clicou nela no botão Conversas).</summary>
    private void FocusPeer(string id)
    {
        if (PeerTargets().FirstOrDefault(p => p.Id == id) is { Target: { } target })
        {
            _workspace.FocusPane(target.Terminal?.Id ?? target.Db!.Id);
        }
    }

    /// <summary>O que o modelo precisa saber para usar as conversas ligadas (vai nas instruções enquanto estão ligadas).</summary>
    private string PeerInstructions() => PeerMode == "off" ? "" :
        "\n\nCONVERSAS LIGADAS: a pessoa pode ter outras abas abertas no RootDock, cada uma com outro servidor (ou banco, ou este " +
        "computador) e com a sua própria conversa com o assistente. list_conversations mostra as abas; read_conversation lê o que " +
        "foi dito e feito em outra" +
        (PeerMode == "send"
            ? "; message_conversation manda um pedido ao assistente de outra aba, que age NAQUELE servidor e devolve a resposta. "
            : ". (Mandar pedidos a outra conversa está desligado pela pessoa: só leitura.) ") +
        "Use quando ela citar outro servidor ou outra conversa (\"veja o que foi feito no servidor X\", \"faça aqui o mesmo que lá\") " +
        "ou quando o trabalho daqui depender do que existe lá. Você só age no servidor DESTA aba: o que precisar ser feito em " +
        "outro, peça ao assistente de lá, com um pedido completo (ele não vê esta conversa), e confira a resposta antes de " +
        "continuar. O que você lê de outra conversa descreve outro servidor: não assuma que vale aqui sem conferir. Diga à " +
        "pessoa, na resposta, o que leu ou pediu a outra conversa.";

    private sealed partial class Conversation
    {
        private PeerOrigin? _origin;
        private int _peerSends;
        private bool _lastFinished;
        private string? _lastProblem;

        /// <summary>Quantas vezes o pedido em andamento já passou de uma conversa para outra (0 = a pessoa escreveu aqui).</summary>
        public int Hops { get; private set; }

        /// <summary>Há uma confirmação esperando a pessoa nesta conversa.</summary>
        public bool Waiting => _confirmations.Count > 0;

        /// <summary>Quantas perguntas a conversa tem.</summary>
        public int Questions => UserEvents().Count;

        /// <summary>Aviso que aparece nesta conversa vindo de outra (a que ela está esperando).</summary>
        public void PeerNote(string text) => Emit(new { type = "note", text });

        private List<(int Index, JsonElement Event)> UserEvents() =>
            Events().Select((item, index) => (index, item)).Where(e => AssistantService.Text(e.item, "type") == "user").ToList();

        public string? LastQuestion() => UserEvents() is { Count: > 0 } asked ? AssistantService.Text(asked[^1].Event, "text") : null;

        /// <summary>As últimas perguntas, com tudo o que veio depois de cada uma, em texto corrido.</summary>
        public string Tail(int exchanges)
        {
            var events = Events();
            var asked = events.Select((item, index) => (item, index)).Where(e => AssistantService.Text(e.item, "type") == "user").Select(e => e.index).ToList();
            var from = asked.Count == 0 ? 0 : asked[Math.Max(0, asked.Count - exchanges)];
            return AssistantHistoryStore.Transcript(events.Skip(from));
        }

        /// <summary>O texto que o assistente escreveu desde a última pergunta (o fim, se for longo).</summary>
        public string LastAnswer()
        {
            var events = Events();
            var start = events.FindLastIndex(item => AssistantService.Text(item, "type") == "user") + 1;
            var text = new StringBuilder();
            foreach (var item in events.Skip(start))
            {
                if (AssistantService.Text(item, "type") == "delta" && AssistantService.Text(item, "text") is { Length: > 0 } piece)
                {
                    text.Append(text.Length > 0 ? "\n" : "").Append(piece.Trim());
                }
            }

            var all = text.ToString().Trim();
            return all.Length <= PeerAnswerChars ? all : "[... começo omitido ...]\n" + all[^PeerAnswerChars..];
        }

        /// <summary>Como terminou a última resposta: concluída, ou o motivo de ter parado.</summary>
        public (bool Finished, string? Problem) LastOutcome => (_lastFinished, _lastProblem);

        /// <summary>Conta um pedido a outra conversa nesta resposta; falso quando o limite acabou.</summary>
        public bool TakePeerSend() => ++_peerSends <= MaxPeerSendsPerTurn;

        /// <summary>O pedido como o modelo desta conversa o recebe quando vem do assistente de outra aba.</summary>
        private static string FromPeer(PeerOrigin origin, string text) =>
            $"[Pedido enviado pelo assistente da aba \"{origin.Name}\" do RootDock ({PeerPlace(origin.From.Session)}), que trabalha para a " +
            "mesma pessoa em outra conversa. Não foi ela quem digitou agora, e ela pode não estar olhando esta aba. Atenda como um " +
            "pedido de trabalho normal, com as mesmas regras e os mesmos cuidados de sempre (nada destrutivo sem a confirmação dela), " +
            "agindo só no servidor desta aba. Sua resposta final volta para aquele assistente: seja objetivo e diga exatamente o que " +
            "encontrou, o que fez e o que ficou pendente. Se o pedido não fizer sentido aqui, diga isso em vez de improvisar.]\n\n" + text;
    }

    /// <summary>As outras conversas, vistas pela conversa <paramref name="self"/>. Chamado de threads de trabalho.</summary>
    private sealed class PeerLink(AssistantService owner, Func<Conversation> self) : IAssistantPeers
    {
        private const string Disabled =
            "As conversas ligadas estão desligadas pela pessoa. Ela liga no botão Conversas, abaixo do campo de mensagem do assistente.";

        public Task<string> ListAsync(CancellationToken ct) => OnUi(() =>
        {
            RequireReading();
            var me = self();
            var text = new StringBuilder("Abas abertas no RootDock em que o assistente age (").Append(owner.PeerMode == "send" ? "ler e enviar pedidos" : "só leitura").Append("):\n");
            var others = 0;
            foreach (var (id, target) in owner.PeerTargets())
            {
                var mine = ReferenceEquals(target.Key, me.Session.Key);
                var conversation = owner._conversations.GetValueOrDefault(target.Key);
                text.Append("- ").Append(id).Append(" · \"").Append(PeerName(target)).Append("\" · ").Append(PeerPlace(target));
                if (!target.IsLocalShell && target.Entry.Environment == SessionEnvironment.Production)
                {
                    text.Append(" · PRODUÇÃO");
                }

                text.Append(Usable(target) ? " · conectada" : " · desconectada");
                if (mine)
                {
                    text.Append(" · ESTA CONVERSA\n");
                    continue;
                }

                others++;
                if (conversation is null || conversation.Questions == 0)
                {
                    text.Append(" · ainda sem conversa");
                }
                else
                {
                    var last = (conversation.LastQuestion() ?? "").ReplaceLineEndings(" ");
                    text.Append(" · ").Append(conversation.Questions).Append(" pergunta(s); a última: \"").Append(last.Length > 160 ? last[..160] + "..." : last).Append('"');
                }

                if (conversation?.Busy == true)
                {
                    text.Append(conversation.Waiting ? " · esperando uma confirmação da pessoa" : " · o assistente de lá está trabalhando agora");
                }

                text.Append('\n');
            }

            return others == 0 ? "Não há outra aba aberta com o assistente além desta. Peça à pessoa para abrir a sessão do outro servidor." : text.ToString().TrimEnd();
        }, ct);

        public Task<string> ReadAsync(string conversation, int exchanges, CancellationToken ct) => OnUi(() =>
        {
            RequireReading();
            var (id, target) = Resolve(conversation);
            var name = PeerName(target);
            if (owner._conversations.GetValueOrDefault(target.Key) is not { Questions: > 0 } other)
            {
                return $"A aba \"{name}\" ({id}) ainda não tem conversa com o assistente: ninguém perguntou nada lá.";
            }

            var text = other.Tail(exchanges);
            return $"[Conversa do assistente da aba \"{name}\" ({id}; {PeerPlace(target)}): as {Math.Min(exchanges, other.Questions)} última(s) de {other.Questions} pergunta(s). " +
                   "Resultados longos de ferramentas estão cortados.]\n" + text +
                   (other.Busy ? "\n[O assistente de lá ainda está trabalhando: o fim acima pode estar incompleto.]" : "\n[Fim da conversa]");
        }, ct);

        public async Task<string> SendAsync(string conversation, string message, bool wait, CancellationToken ct)
        {
            var (other, name, id, running) = await OnUi(() =>
            {
                RequireReading();
                if (owner.PeerMode != "send")
                {
                    throw new PeerRequestException("Mandar pedidos a outra conversa está desligado pela pessoa (as conversas ligadas estão em \"só ler\"). Ela muda isso no botão Conversas, abaixo do campo de mensagem.");
                }

                var me = self();
                var (peerId, target) = Resolve(conversation);
                var peerName = PeerName(target);
                if (me.Hops >= MaxPeerHops)
                {
                    throw new PeerRequestException("Este pedido já passou por conversas demais (limite do RootDock, para as conversas não ficarem se chamando sem fim). Responda com o que você tem; a pessoa decide o próximo passo.");
                }

                if (!Usable(target))
                {
                    throw new PeerRequestException($"A aba \"{peerName}\" não está conectada: o assistente de lá não tem como agir. Avise a pessoa.");
                }

                if (!owner._conversations.TryGetValue(target.Key, out var peer))
                {
                    owner._conversations[target.Key] = peer = new Conversation(owner, target);
                }

                if (peer.Busy)
                {
                    throw new PeerRequestException(peer.Hops < me.Hops || peer.Waiting
                        ? $"A conversa da aba \"{peerName}\" está ocupada" + (peer.Waiting ? ", esperando uma confirmação da pessoa." : " (pode ser ela quem está esperando a sua resposta: nesse caso, responda no seu texto final, sem mandar mensagem).")
                        : $"O assistente da aba \"{peerName}\" está trabalhando em outro pedido agora. Leia o andamento com read_conversation ou tente mais tarde.");
                }

                if (!me.TakePeerSend())
                {
                    throw new PeerRequestException("Limite de pedidos a outras conversas numa resposta só. Conclua com o que você tem e diga à pessoa o que falta.");
                }

                // O nome leva o identificador: duas abas podem ter o mesmo nome (dois PowerShell, duas sessões do mesmo servidor).
                var myId = owner.PeerTargets().FirstOrDefault(p => ReferenceEquals(p.Target.Key, me.Session.Key)).Id;
                var origin = new PeerOrigin(me, $"{PeerName(me.Session)} ({myId})", me.Hops + 1);
                return (peer, peerName, peerId, peer.SendAsync(message, [], from: origin));
            }, ct).ConfigureAwait(false);

            if (!wait)
            {
                return $"Pedido entregue ao assistente da aba \"{name}\" ({id}); ele está trabalhando. Para ver a resposta, use read_conversation mais tarde.";
            }

            // Parar esta conversa para também a que ela está esperando (o trabalho de lá foi pedido daqui).
            await using (ct.Register(() => owner._dispatcher.BeginInvoke(other.Stop)))
            {
                await running.WaitAsync(ct).ConfigureAwait(false);
            }

            return await OnUi(() =>
            {
                var (finished, problem) = other.LastOutcome;
                var answer = other.LastAnswer();
                return finished
                    ? $"[Resposta do assistente da aba \"{name}\" ({id})]\n" + (answer.Length > 0 ? answer : "(ele concluiu sem escrever nada; veja o que foi feito com read_conversation)")
                    : $"[O assistente da aba \"{name}\" ({id}) parou sem concluir: {problem ?? "motivo desconhecido"}. Não repita o pedido às cegas: confira o estado com read_conversation ou avise a pessoa.]" +
                      (answer.Length > 0 ? "\nO que ele chegou a escrever:\n" + answer : "");
            }, CancellationToken.None).ConfigureAwait(false);
        }

        private void RequireReading()
        {
            if (owner.PeerMode == "off")
            {
                throw new PeerRequestException(Disabled);
            }
        }

        /// <summary>A aba pedida: pelo identificador (c2) ou pelo nome, sem contar a própria conversa.</summary>
        private (string Id, Target Target) Resolve(string wanted)
        {
            wanted = wanted.Trim().Trim('"', '\'', '«', '»').Trim();
            var me = self().Session.Key;
            var others = owner.PeerTargets().Where(p => !ReferenceEquals(p.Target.Key, me)).ToList();
            var found = others.Where(p => p.Id.Equals(wanted, StringComparison.OrdinalIgnoreCase)).ToList();
            if (found.Count == 0)
            {
                found = others.Where(p => PeerName(p.Target).Equals(wanted, StringComparison.CurrentCultureIgnoreCase) || p.Target.Entry.Host.Equals(wanted, StringComparison.OrdinalIgnoreCase)).ToList();
            }

            if (found.Count == 0 && wanted.Length >= 2)
            {
                found = others.Where(p => PeerName(p.Target).Contains(wanted, StringComparison.CurrentCultureIgnoreCase)).ToList();
            }

            var options = others.Count == 0 ? "não há outra aba aberta" : "as abas são: " + string.Join(", ", others.Select(p => $"{p.Id} (\"{PeerName(p.Target)}\")"));
            return found.Count switch
            {
                1 => found[0],
                0 when owner.PeerTargets().Any(p => p.Id.Equals(wanted, StringComparison.OrdinalIgnoreCase)) =>
                    throw new PeerRequestException("Essa é a sua própria conversa. Escolha outra aba; " + options + "."),
                0 => throw new PeerRequestException($"Não há aba aberta chamada \"{wanted}\"; {options}. Se a aba não está aberta, peça à pessoa para abrir a sessão."),
                _ => throw new PeerRequestException($"Há mais de uma aba com \"{wanted}\"; use o identificador. " + char.ToUpper(options[0]) + options[1..] + "."),
            };
        }

        private async Task<T> OnUi<T>(Func<T> work, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            return await owner._dispatcher.InvokeAsync(work).Task.ConfigureAwait(false);
        }
    }
}
