using Dante.Application.Execucoes;
using Dante.Application.IntegracaoDeCodigo;
using Dante.Domain.Execucoes;

namespace Dante.Application.Esteira;

public enum TipoDePassoDaEsteira
{
    // Nada a fazer agora: agentes trabalhando, conta em espera ou decisão do dono pendente. O CI nunca é esperado (#497, AD-163).
    Aguardar,
    // Conduzir a ação do catálogo até Executada: pedir, aprovar pela autorização prévia (se concedida) e executar.
    Agir,
    LiberarRoteiro,
    AprovarArtefato,
    CorrigirArtefato,
    // Artefato revisado cuja validação o host não conseguiu rodar: ela roda de novo, no mesmo hash (#469, AD-148).
    Revalidar,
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
    // A PR está aberta no head publicado e o host declara o disparo do CI manual do projeto (#417, AD-132). O CI não é consultado
    // (#497, AD-163): o disparo é feito uma vez por head e a esteira segue. Em Acoes, o disparo que conta é só o deste head.
    public bool CiADisparar { get; init; }
    // O passo voltou à fila esperando a renovação da credencial do provider no host (AD-141): nenhum agente trabalha.
    public bool AguardandoCredencial { get; init; }
    // Por que o próximo passo ainda não começou, quando ele espera vaga, capacidade ou o host (#469).
    public string? EsperaNaFila { get; init; }
    // O que ainda pode ser recuperado numa execução parada; nulo quando nada pode.
    public RecuperacaoPossivelDto? Recuperacao { get; init; }
    // A vez é a correção de uma PR devolvida pela revisão humana (#240, AD-165): a PR já existe, a retomada (o claim) tira a Issue de
    // status:review, e o resultado aprovado vai à PR pelo avanço da branch, sem nova publicação, PR ou disparo do CI. Publicada ou
    // interrompida, o encaminhamento devolve a Issue a status:review antes de a vez terminar.
    public bool Devolucao { get; init; }
}

// O próximo passo de uma Issue sob a autorização prévia (#369, AD-99). Função pura sobre o ledger, sem estado próprio: a ordem é a
// do plano Sombra (AD-85), e cada passo só existe depois de o anterior estar gravado. Nunca há passo de merge. Depois da PR aberta, a
// Issue vai à revisão humana sem esperar o CI (#497, AD-163): o estado dele é só um sinal na interface.
public static class DecisaoDaEsteira
{
    // Pedido que terminou comprovadamente sem efeito (fato mudou, provedor indisponível) é refeito; depois disso, uma pessoa olha.
    public const int MaximoSemEfeito = 3;

    private static readonly DefinicaoDeAcao[] AposAprovacao =
        [CatalogoDeAcoes.EntregarArtefatoDoRoteiro, CatalogoDeAcoes.PublicarBranch, CatalogoDeAcoes.AbrirPullRequest];

    // Na correção de uma PR devolvida (#240, AD-165): o commit da correção sobre o head publicado, o avanço da branch da PR (#416), sem
    // reescrever o histórico, e o encaminhamento que devolve a Issue a status:review. Depois, a vaga fica livre, sem consultar nem esperar
    // o CI.
    private static readonly DefinicaoDeAcao[] AposAprovacaoDaDevolucao =
        [CatalogoDeAcoes.EntregarArtefatoDoRoteiro, CatalogoDeAcoes.AtualizarBranch, CatalogoDeAcoes.EncaminharParaRevisao];

    public const string CorrecaoPublicada = "correção publicada na PR; de volta à sua revisão";

    public static PassoDaEsteira Decidir(FatosDaEsteira fatos)
    {
        ArgumentNullException.ThrowIfNull(fatos);
        if (fatos is { Recuperacao: { } recuperacao, Execucao: EstadoDaExecucao.Falhou or EstadoDaExecucao.Bloqueada or EstadoDaExecucao.Interrompida } &&
            fatos.Concedidas.Contains(AutorizacaoPrevia.DecidirArtefato))
            return new(TipoDePassoDaEsteira.Recuperar, Juntar(recuperacao.Descricao, fatos.MotivoDaExecucao));
        switch (fatos.Execucao)
        {
            case EstadoDaExecucao.Falhou or EstadoDaExecucao.Cancelada:
                return FimSemEntrega(fatos, Juntar($"execução {Nome(fatos.Execucao)}", fatos.MotivoDaExecucao));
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
        if (fatos.Devolucao)
        {
            // O encaminhamento de volta a status:review só é pedido antes do avanço quando a esteira decidiu parar a correção: a decisão
            // não é refeita, e o avanço não é tentado depois dela, mesmo sem o motivo gravado (o host sem o ledger de eventos).
            if (fatos.Acoes.ContainsKey(CatalogoDeAcoes.EncaminharParaRevisao.Nome) && Pendencia(fatos, CatalogoDeAcoes.AtualizarBranch) is not null)
                return FimSemEntrega(fatos, "a correção foi interrompida antes de ser publicada");
            foreach (var acao in AposAprovacaoDaDevolucao)
                if (Pendencia(fatos, acao) is { } pendencia) return pendencia;
            return new(TipoDePassoDaEsteira.Entregar, CorrecaoPublicada);
        }
        foreach (var acao in AposAprovacao)
            if (Pendencia(fatos, acao) is { } pendencia) return pendencia;
        // O avanço da branch da PR (#416) não é uma etapa da ordem, mas o disparo e o encaminhamento leem o head dela: em execução ou
        // incerto, nada segue antes de ele ser conferido. Nunca é pedido nem repetido aqui.
        if (fatos.Acoes.TryGetValue(CatalogoDeAcoes.AtualizarBranch.Nome, out var avanco) &&
            avanco.Estado is EstadoDaAprovacaoDeAcao.EmExecucao or EstadoDaAprovacaoDeAcao.Incerto &&
            Pendencia(fatos, CatalogoDeAcoes.AtualizarBranch) is { } conferencia) return conferencia;
        if (Disparo(fatos) is { } disparo) return disparo;
        return Pendencia(fatos, CatalogoDeAcoes.EncaminharParaRevisao) ??
            new(TipoDePassoDaEsteira.Entregar, "PR pronta para o seu merge");
    }

    // O fim de uma vez sem entrega. Na correção de uma PR devolvida (#240, AD-165) cuja retomada já tirou a Issue de status:review, o
    // encaminhamento a devolve antes (mesma ação, mesmas conferências de PR aberta e head publicado); se ele não puder acontecer, a vez
    // termina do mesmo jeito, com o motivo dele junto, e nada é repetido.
    public static PassoDaEsteira FimSemEntrega(FatosDaEsteira fatos, string motivo)
    {
        ArgumentNullException.ThrowIfNull(fatos);
        if (!fatos.Devolucao || !fatos.Acoes.TryGetValue(CatalogoDeAcoes.ReivindicarIssue.Nome, out var retomada) ||
            retomada.Estado != EstadoDaAprovacaoDeAcao.Executada)
            return new(TipoDePassoDaEsteira.Encerrar, motivo);
        return Pendencia(fatos, CatalogoDeAcoes.EncaminharParaRevisao) switch
        {
            null => new(TipoDePassoDaEsteira.Encerrar, motivo),
            { Tipo: TipoDePassoDaEsteira.ChamarPessoa } semRetorno =>
                new(TipoDePassoDaEsteira.Encerrar, $"{motivo}; a Issue não voltou a {TransicoesDeStatus.EmRevisao} ({semRetorno.Motivo})"),
            var retorno => retorno
        };
    }

    // O CI manual só é disparado sob a autorização que inclui a ação, uma vez por head, e nunca segura a entrega (#497, AD-163):
    // pedido ou aprovado, é executado; em execução, espera o fim da chamada; qualquer outro desfecho (executado, incerto, sem efeito,
    // recusado) segue para o encaminhamento, sem repetir nem esperar o CI aparecer. Pedido o encaminhamento, a vez do disparo passou: a
    // recusa que não deixa registro no ledger também não volta a ser tentada.
    private static PassoDaEsteira? Disparo(FatosDaEsteira fatos)
    {
        var acao = CatalogoDeAcoes.DispararCi;
        if (!fatos.CiADisparar || !fatos.Concedidas.Contains(acao.Nome) ||
            fatos.Acoes.ContainsKey(CatalogoDeAcoes.EncaminharParaRevisao.Nome)) return null;
        if (!fatos.Acoes.TryGetValue(acao.Nome, out var situacao)) return new(TipoDePassoDaEsteira.Agir, acao.Descricao, acao);
        return situacao.Estado switch
        {
            EstadoDaAprovacaoDeAcao.Pendente or EstadoDaAprovacaoDeAcao.Aprovada =>
                new(TipoDePassoDaEsteira.Agir, acao.Descricao, acao, situacao.Id),
            EstadoDaAprovacaoDeAcao.EmExecucao => Aguardar($"{acao.Nome} em execução"),
            _ => null
        };
    }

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
