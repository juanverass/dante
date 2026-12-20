using Dante.Application.Execucoes;
using Dante.Domain.Execucoes;

namespace Dante.Application.Esteira;

public enum TipoDePassoDaEsteira
{
    // Nada a fazer agora: agentes trabalhando, conta em espera, CI rodando ou decisão do dono pendente.
    Aguardar,
    // Conduzir a ação do catálogo até Executada: pedir, aprovar pela autorização prévia (se concedida) e executar.
    Agir,
    LiberarRoteiro,
    AprovarArtefato,
    CorrigirArtefato,
    // Artefato revisado cuja validação o host não conseguiu rodar: ela roda de novo, no mesmo hash (#469, AD-148).
    Revalidar,
    ConferirCi,
    // Causa que a esteira resolve sozinha, dentro do limite do host (#450, AD-142): a mesma execução continua.
    Recuperar,
    Entregar,
    // Só uma pessoa resolve; a esteira para esta Issue e libera a vaga do projeto.
    ChamarPessoa,
    // A execução terminou sem entrega.
    Encerrar
}

public sealed record PassoDaEsteira(TipoDePassoDaEsteira Tipo, string Motivo, DefinicaoDeAcao? Acao = null, Guid? Aprovacao = null);

// Última situação de uma ação da execução, e quantos pedidos dela já terminaram sem efeito.
public sealed record SituacaoDaAcao(Guid Id, EstadoDaAprovacaoDeAcao Estado, string? Motivo, int SemEfeito)
{
    // Só de um Incerto que se confere por leitura (#454, AD-144); nulo nos demais.
    public ConferenciaDoEfeito? Conferencia { get; init; }
}

// O que o provedor mostra agora sobre um efeito incerto.
public enum ConferenciaDoEfeito
{
    // Exatamente o estado aprovado: o efeito aconteceu.
    Confirmado,
    // Ainda não aparece (ou não deu para ler), e a janela de conferência não acabou.
    Pendente,
    // Não apareceu na janela.
    NaoConfirmado
}

// Fatos de uma Issue em andamento, todos do ledger e lidos agora: depois de um reinício, a decisão é a mesma.
public sealed record FatosDaEsteira
{
    public required EstadoDaExecucao Execucao { get; init; }
    public string? MotivoDaExecucao { get; init; }
    public required bool AguardandoClaim { get; init; }
    public required IReadOnlyDictionary<string, SituacaoDaAcao> Acoes { get; init; }
    public required IReadOnlySet<string> Concedidas { get; init; }
    public bool ArtefatoPendente { get; init; }
    // Validação do artefato pendente; nula quando ele não foi validado.
    public SituacaoDaValidacao? Validacao { get; init; }
    public bool PodeCorrigir { get; init; }
    // Nulo: ainda não conferido para o head da PR.
    public bool? CiAprovado { get; init; }
    // Nenhum CI começou no head publicado da PR, e o host declara o disparo do CI manual do projeto (#417, AD-132). Em Acoes, o
    // disparo que conta é só o deste head.
    public bool CiADisparar { get; init; }
    // O passo voltou à fila esperando a renovação da credencial do provider no host (AD-141): nenhum agente trabalha.
    public bool AguardandoCredencial { get; init; }
    // Por que o próximo passo ainda não começou, quando ele espera vaga, capacidade ou o host (#469).
    public string? EsperaNaFila { get; init; }
    // O que ainda pode ser recuperado numa execução parada; nulo quando nada pode.
    public RecuperacaoPossivelDto? Recuperacao { get; init; }
}

// O próximo passo de uma Issue sob a autorização prévia (#369, AD-99). Função pura sobre o ledger, sem estado próprio: a ordem é a
// do plano Sombra (AD-85), e cada passo só existe depois de o anterior estar gravado. Nunca há passo de merge.
public static class DecisaoDaEsteira
{
    // Pedido que terminou comprovadamente sem efeito (fato mudou, provedor indisponível) é refeito; depois disso, uma pessoa olha.
    public const int MaximoSemEfeito = 3;

    private static readonly DefinicaoDeAcao[] AposAprovacao =
        [CatalogoDeAcoes.EntregarArtefatoDoRoteiro, CatalogoDeAcoes.PublicarBranch, CatalogoDeAcoes.AbrirPullRequest];

    public static PassoDaEsteira Decidir(FatosDaEsteira fatos)
    {
        ArgumentNullException.ThrowIfNull(fatos);
        if (fatos is { Recuperacao: { } recuperacao, Execucao: EstadoDaExecucao.Falhou or EstadoDaExecucao.Bloqueada or EstadoDaExecucao.Interrompida } &&
            fatos.Concedidas.Contains(AutorizacaoPrevia.DecidirArtefato))
            return new(TipoDePassoDaEsteira.Recuperar, Juntar(recuperacao.Descricao, fatos.MotivoDaExecucao));
        switch (fatos.Execucao)
        {
            case EstadoDaExecucao.Falhou or EstadoDaExecucao.Cancelada:
                return new(TipoDePassoDaEsteira.Encerrar, Juntar($"execução {Nome(fatos.Execucao)}", fatos.MotivoDaExecucao));
            case EstadoDaExecucao.Bloqueada or EstadoDaExecucao.Interrompida or EstadoDaExecucao.AguardandoEntrada:
                return Pessoa(Juntar($"execução {Nome(fatos.Execucao)}", fatos.MotivoDaExecucao));
        }
        if (fatos.AguardandoClaim)
        {
            return Pendencia(fatos, CatalogoDeAcoes.ReivindicarIssue) ??
                new(TipoDePassoDaEsteira.LiberarRoteiro, "claim executado", Aprovacao: fatos.Acoes[CatalogoDeAcoes.ReivindicarIssue.Nome].Id);
        }
        if (fatos.Execucao != EstadoDaExecucao.Concluida)
            return fatos.ArtefatoPendente ? Artefato(fatos)
                : Aguardar(fatos.AguardandoCredencial ? ControleDeContas.AguardandoRenovacao
                    : fatos.EsperaNaFila is { } espera ? $"na fila: {espera}" : "agentes trabalhando");
        foreach (var acao in AposAprovacao)
            if (Pendencia(fatos, acao) is { } pendencia) return pendencia;
        // O avanço da branch da PR (#416) não é uma etapa da ordem, mas o CI e o encaminhamento leem o head dela: em execução ou
        // incerto, nada segue antes de ele ser conferido. Nunca é pedido nem repetido aqui.
        if (fatos.Acoes.TryGetValue(CatalogoDeAcoes.AtualizarBranch.Nome, out var avanco) &&
            avanco.Estado is EstadoDaAprovacaoDeAcao.EmExecucao or EstadoDaAprovacaoDeAcao.Incerto &&
            Pendencia(fatos, CatalogoDeAcoes.AtualizarBranch) is { } conferencia) return conferencia;
        if (fatos.CiAprovado is null) return CiNaoConferido(fatos);
        if (fatos.CiAprovado == false) return Pessoa("o CI da PR falhou");
        return Pendencia(fatos, CatalogoDeAcoes.EncaminharParaRevisao) ??
            new(TipoDePassoDaEsteira.Entregar, "PR pronta para o seu merge");
    }

    // O CI manual só é disparado sob a autorização que inclui a ação, uma vez por head; sem ela, a conferência segue como antes e, sem
    // CI, uma pessoa o dispara. Disparado, espera a execução aparecer.
    private static PassoDaEsteira CiNaoConferido(FatosDaEsteira fatos) =>
        fatos.CiADisparar && fatos.Concedidas.Contains(CatalogoDeAcoes.DispararCi.Nome)
            ? Pendencia(fatos, CatalogoDeAcoes.DispararCi) ?? Aguardar("CI disparado; aguardando a execução aparecer")
            : new(TipoDePassoDaEsteira.ConferirCi, "PR aberta");

    // Aprovar sozinho exige a concessão, o veredito do revisor (o gate só abre com ele) e build e testes aprovados no mesmo hash.
    private static PassoDaEsteira Artefato(FatosDaEsteira fatos)
    {
        if (!fatos.Concedidas.Contains(AutorizacaoPrevia.DecidirArtefato)) return Aguardar("o resultado espera a sua decisão");
        return fatos.Validacao switch
        {
            SituacaoDaValidacao.Aprovada => new(TipoDePassoDaEsteira.AprovarArtefato, "revisão e validação aprovadas"),
            SituacaoDaValidacao.Reprovada when fatos.PodeCorrigir =>
                new(TipoDePassoDaEsteira.CorrigirArtefato, "build ou testes reprovados"),
            SituacaoDaValidacao.Reprovada => Pessoa("build ou testes reprovados e sem rodada de correção"),
            SituacaoDaValidacao.Indisponivel => new(TipoDePassoDaEsteira.Revalidar, "a validação não pôde rodar; o host tenta de novo"),
            _ => Pessoa("o resultado não tem validação de build e testes; declare-a ou decida você")
        };
    }

    // Nulo quando a ação já está executada.
    private static PassoDaEsteira? Pendencia(FatosDaEsteira fatos, DefinicaoDeAcao acao)
    {
        if (!fatos.Acoes.TryGetValue(acao.Nome, out var situacao)) return new(TipoDePassoDaEsteira.Agir, acao.Descricao, acao);
        var concedida = fatos.Concedidas.Contains(acao.Nome);
        return situacao.Estado switch
        {
            EstadoDaAprovacaoDeAcao.Executada => null,
            EstadoDaAprovacaoDeAcao.Aprovada => new(TipoDePassoDaEsteira.Agir, acao.Descricao, acao, situacao.Id),
            EstadoDaAprovacaoDeAcao.Pendente => concedida ? new(TipoDePassoDaEsteira.Agir, acao.Descricao, acao, situacao.Id)
                : Aguardar($"{acao.Nome} espera a sua aprovação"),
            EstadoDaAprovacaoDeAcao.EmExecucao => Aguardar($"{acao.Nome} em execução"),
            // O registro incerto não muda nem é refeito: o provedor é que mostra a ação cumprida.
            EstadoDaAprovacaoDeAcao.Incerto when situacao.Conferencia == ConferenciaDoEfeito.Confirmado => null,
            EstadoDaAprovacaoDeAcao.Incerto when situacao.Conferencia == ConferenciaDoEfeito.Pendente =>
                Aguardar($"conferindo no provedor o efeito de {acao.Nome}"),
            EstadoDaAprovacaoDeAcao.Incerto => Pessoa(Juntar($"{acao.Nome} com efeito incerto; nada é repetido", situacao.Motivo)),
            EstadoDaAprovacaoDeAcao.Recusada => Pessoa($"você recusou {acao.Nome}"),
            _ => situacao.SemEfeito < MaximoSemEfeito ? new(TipoDePassoDaEsteira.Agir, acao.Descricao, acao)
                : Pessoa(Juntar($"{acao.Nome} não teve efeito {situacao.SemEfeito} vezes", situacao.Motivo))
        };
    }

    private static PassoDaEsteira Aguardar(string motivo) => new(TipoDePassoDaEsteira.Aguardar, motivo);

    private static PassoDaEsteira Pessoa(string motivo) => new(TipoDePassoDaEsteira.ChamarPessoa, motivo);

    private static string Juntar(string texto, string? motivo) => string.IsNullOrWhiteSpace(motivo) ? texto : $"{texto}: {motivo}";

    private static string Nome(EstadoDaExecucao estado) => estado switch
    {
        EstadoDaExecucao.Falhou => "falhou",
        EstadoDaExecucao.Cancelada => "cancelada",
        EstadoDaExecucao.Bloqueada => "bloqueada",
        EstadoDaExecucao.Interrompida => "interrompida",
        _ => "aguardando entrada"
    };
}
