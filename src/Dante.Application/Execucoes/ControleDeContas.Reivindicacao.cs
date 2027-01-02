using Dante.Domain.Agentes;

namespace Dante.Application.Execucoes;

// Vagas reservadas junto com a reivindicação da fila (#490, AD-157). Antes de cada reivindicação, ReservarParaReivindicacao separa
// uma vaga provisória em cada conta aberta e monta o retrato com elas; a reivindicação mantém só a da conta do trabalho escolhido e
// devolve as outras, também quando falha ou não acha trabalho. Assim duas reivindicações nunca contam a mesma vaga, e a falta de vaga
// é vista antes de pegar o trabalho, não depois. Quem executa o trabalho recebe a vaga mantida pela OcuparAsync da mesma conta (a
// guarda continua conferindo saturação, cota e credencial); numa troca de agente pela continuidade, a reservada é devolvida e a
// guarda ocupa vaga na outra conta. Toda vaga ocupada no fluxo de um trabalho com projeto conta para esse projeto na conta em que
// foi ocupada, venha da reivindicação ou da guarda (troca de agente, segunda sessão).
public sealed partial class ControleDeContas
{
    // Início do motivo gravado no trabalho que espera vaga: é o que a esteira mostra.
    public const string AguardandoVaga = "Aguardando vaga";

    // Vagas em uso e última vez atendida, por conta e projeto, de toda vaga ocupada por um trabalho com projeto.
    private readonly Dictionary<(AgentKind Conta, string Projeto), int> emUsoPorProjeto = [];
    private readonly Dictionary<(AgentKind Conta, string Projeto), long> ultimaVez = [];
    private long vezes;
    // O trabalho em curso neste fluxo assíncrono: a vaga mantida pela reivindicação dele e o projeto.
    private readonly AsyncLocal<TrabalhoEmCurso?> emCurso = new();

    // Chamado a cada vaga liberada fora de uma reivindicação (o Worker acorda a fila por aqui).
    public Action? AoLiberarVaga { get; init; }

    // Classe: só na distribuição justa; nula, a reserva para pessoas não se aplica às ocupações da guarda.
    private sealed record TrabalhoEmCurso(Vaga? Reservada, string? Projeto, ClasseDoTrabalho? Classe);

    private static string MotivoDaReserva(AgentKind conta, OpcoesDaConta limites) =>
        $"{AguardandoVaga}: {limites.ReservaParaPessoas} vaga(s) da conta {conta} reservada(s) para pedidos de pessoas";

    public ReservaDaReivindicacao ReservarParaReivindicacao()
    {
        lock (gate)
        {
            var provisorias = new Dictionary<AgentKind, IDisposable>();
            var retrato = Retratar(provisorias);
            return new ReservaDaReivindicacao(this, provisorias, retrato);
        }
    }

    // O mesmo retrato sem reservar vaga: só para registrar o motivo de quem espera quando o processador não vai reivindicar (todos os
    // slots ocupados). Nunca serve para reivindicar.
    public RetratoDasContas Retratar()
    {
        lock (gate) return Retratar(null);
    }

    // Sob o gate. Com provisorias, cada conta aberta ganha uma vaga provisória.
    private RetratoDasContas Retratar(Dictionary<AgentKind, IDisposable>? provisorias)
    {
        var contas = new List<ContaNoRetrato>();
        DateTimeOffset? abertura = null;
        foreach (var (conta, limites) in opcoes.OrderBy(par => par.Key))
        {
            if (SaturadaAte(conta) is { } ate)
            {
                // A cota e o reset lidos (#494, AD-158) também aqui: com a distribuição justa, é este o motivo que a fila mostra.
                var detalhe = DetalheDaSaturacao(conta);
                contas.Add(new ContaNoRetrato(conta, false, false,
                    $"{AguardandoVaga}: a conta {conta} atingiu o limite do provider até {ate:yyyy-MM-dd HH:mm} UTC" +
                    (detalhe is null ? "" : $" ({detalhe})"), Saturada: true));
                if (abertura is null || ate < abertura) abertura = ate;
                continue;
            }
            var livres = limites.SessoesSimultaneas - ativas.GetValueOrDefault(conta);
            if (livres <= 0)
            {
                contas.Add(new ContaNoRetrato(conta, false, false,
                    $"{AguardandoVaga}: as {limites.SessoesSimultaneas} vaga(s) da conta {conta} estão ocupadas"));
                continue;
            }
            if (provisorias is not null)
            {
                ativas[conta] = ativas.GetValueOrDefault(conta) + 1;
                provisorias[conta] = new Vaga(this, conta, tentativa: true);
            }
            var continuo = livres > limites.ReservaParaPessoas;
            contas.Add(new ContaNoRetrato(conta, true, continuo, continuo ? null : MotivoDaReserva(conta, limites)));
        }
        var projetos = emUsoPorProjeto.Keys.Union(ultimaVez.Keys)
            .Select(chave => new ProjetoNaConta(chave.Conta, chave.Projeto, emUsoPorProjeto.GetValueOrDefault(chave),
                ultimaVez.GetValueOrDefault(chave)))
            .ToArray();
        return new RetratoDasContas(contas, projetos, abertura);
    }

    // O trabalho em curso neste fluxo usa a vaga mantida pela sua reivindicação (a primeira OcuparAsync da mesma conta a adota); toda
    // vaga que a guarda ocupar nele conta para o projeto e, com a classe, respeita a reserva para pessoas (troca de agente, sessões
    // seguintes).
    public void UsarVagaReservada(IDisposable? vaga, string? projeto = null, ClasseDoTrabalho? classe = null) =>
        emCurso.Value = new TrabalhoEmCurso(vaga as Vaga, projeto, classe);

    private string? ProjetoEmCurso => emCurso.Value?.Projeto;
    private ClasseDoTrabalho? ClasseEmCurso => emCurso.Value?.Classe;

    private Vaga? AdotarReservada(AgentKind conta)
    {
        if (emCurso.Value?.Reservada is not { } vaga) return null;
        if (vaga.Conta == conta) return vaga.Adotar() ? vaga : null;
        // Outra conta (troca de agente): a vaga reservada não serve e não fica presa enquanto o trabalho roda.
        if (vaga.Adotar()) vaga.Dispose();
        return null;
    }

    // Sob o gate: a vaga passa a contar para o projeto na sua conta, e o projeto é o atendido mais recente ali.
    private void ContarNoProjeto(Vaga vaga, string projeto)
    {
        var chave = (vaga.Conta, projeto);
        vaga.Projeto = projeto;
        emUsoPorProjeto[chave] = emUsoPorProjeto.GetValueOrDefault(chave) + 1;
        ultimaVez[chave] = ++vezes;
    }

    // Sob o gate.
    private void MenosUmDoProjeto(AgentKind conta, string projeto)
    {
        var chave = (conta, projeto);
        if (emUsoPorProjeto.GetValueOrDefault(chave) <= 1) emUsoPorProjeto.Remove(chave);
        else emUsoPorProjeto[chave]--;
    }

    public sealed class ReservaDaReivindicacao : IDisposable
    {
        private readonly ControleDeContas controle;
        private readonly Dictionary<AgentKind, Vaga> provisorias;

        // As vagas são as provisórias que o controle acabou de contar, todas Vaga.
        internal ReservaDaReivindicacao(ControleDeContas controle, IReadOnlyDictionary<AgentKind, IDisposable> provisorias,
            RetratoDasContas retrato)
        {
            this.controle = controle;
            this.provisorias = provisorias.ToDictionary(par => par.Key, par => (Vaga)par.Value);
            Retrato = retrato;
        }

        public RetratoDasContas Retrato { get; }

        // A vaga da conta do trabalho reivindicado, agora do projeto dele; as demais voltam. Nula quando a conta não tinha vaga
        // reservada (fora do retrato): a guarda decide na OcuparAsync.
        public IDisposable? Manter(AgentKind conta, string projeto)
        {
            ArgumentNullException.ThrowIfNull(projeto);
            Vaga? vaga;
            lock (controle.gate)
            {
                if (provisorias.Remove(conta, out vaga))
                {
                    vaga.Tentativa = false;
                    controle.ContarNoProjeto(vaga, projeto);
                }
            }
            Dispose();
            return vaga;
        }

        // Devolve as vagas provisórias que não foram mantidas.
        public void Dispose()
        {
            Vaga[] restantes;
            lock (controle.gate)
            {
                restantes = [.. provisorias.Values];
                provisorias.Clear();
            }
            foreach (var vaga in restantes) vaga.Dispose();
        }
    }
}
