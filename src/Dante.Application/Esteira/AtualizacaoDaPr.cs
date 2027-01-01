using Dante.Application.Execucoes;
using Dante.Domain.Execucoes;

namespace Dante.Application.Esteira;

// A PR diante da branch principal, lida agora.
public enum SituacaoFrenteAPrincipal
{
    // Não deu para ler: nada é feito com base num palpite.
    Desconhecida,
    EmDia,
    Atrasada,
    EmConflito
}

// Onde está a atualização corrente da PR (a última integração e o que veio depois dela).
public enum EtapaDaAtualizacao
{
    // Nenhuma integração em curso: a anterior, se houve, já foi publicada.
    Nenhuma,
    // Merge sem conflito gravado na worktree; falta validar e publicar.
    Integrada,
    // Merge com conflito na worktree; a branch não andou.
    EmConflito,
    ConflitoEmMigration,
    Recusada,
    Incerta,
    // O merge resolvido foi gravado depois da revisão e da validação; falta publicar.
    Concluida
}

public enum TipoDePassoDaAtualizacao
{
    // Em dia, ou nada que a esteira possa fazer agora.
    Nada,
    // Algo em curso (a publicação executando, conferida no provedor): a esteira volta depois.
    Aguardar,
    Integrar,
    // Uma rodada do implementador para resolver o conflito na mesma worktree.
    CorrigirConflito,
    Validar,
    // A resolução mudou o artefato: o revisor olha de novo.
    Revisar,
    // Gravar o merge resolvido, exatamente no hash revisado e validado.
    Concluir,
    // A atualização da branch da PR (AD-131), pelo gateway.
    Publicar,
    ChamarPessoa
}

public sealed record PassoDaAtualizacao(TipoDePassoDaAtualizacao Tipo, string Motivo, Guid? Aprovacao = null);

// Fatos de uma PR do D.A.N.T.E., todos do ledger, dos eventos da atualização e do provedor, lidos agora.
public sealed record FatosDaAtualizacaoDaPr
{
    // A PR foi aberta pelo D.A.N.T.E. nesta execução (ProvaDaAbertura, AD-131). Outra PR nunca é tocada.
    public required bool PrDoDante { get; init; }
    // Fechada ou mesclada: nada a atualizar.
    public bool PrAberta { get; init; } = true;
    public required SituacaoFrenteAPrincipal Situacao { get; init; }
    // A branch remota tem commit fora da cadeia que o D.A.N.T.E. publicou: de uma pessoa, ou de outra via.
    public bool CommitAlheio { get; init; }
    // Quantas atualizações desta PR já foram publicadas (eventos da atualização e ledger: persiste entre reinícios).
    public required int AtualizacoesPublicadas { get; init; }
    // O dono já foi chamado nesta situação (mesma principal) e ainda não mudou nada: não se chama de novo.
    public string? AguardandoDono { get; init; }
    public EtapaDaAtualizacao Etapa { get; init; }
    public string? Motivo { get; init; }
    public IReadOnlyList<string> Migrations { get; init; } = [];
    // Migrations do conflito que não couberam no evento: o motivo diz quantas faltam na lista.
    public int MigrationsNaoListadas { get; init; }
    // A rodada do implementador para o conflito já começou (há uma só; a que caiu no meio também conta). Quem lê os fatos segura a
    // trava da worktree, então uma rodada começada e sem término registrado não está mais escrevendo: o processo dela morreu.
    public bool RodadaDoImplementadorFeita { get; init; }
    // A rodada terminou com falha registrada (sessão recusada, turno que não terminou): o motivo, do host. Não há segunda rodada.
    public string? FalhaDaRodada { get; init; }
    // A revisão do hash atual terminou sem veredito: o motivo, do host. Não há segunda revisão do mesmo artefato.
    public string? FalhaDaRevisao { get; init; }
    // O artefato a publicar é exatamente a árvore da principal: a PR não muda mais nada nela (outra PR já trouxe a mesma
    // alteração). Uma atualização assim não tem o que publicar; é do dono.
    public bool SemDiferenca { get; init; }
    // Hash do artefato a publicar, lido agora: a resolução na worktree (EmConflito) ou o commit de merge gravado
    // (Integrada e Concluida), sempre contra o head publicado. Nulo quando não pôde ser lido ou não é o merge registrado.
    public string? HashAtual { get; init; }
    // A árvore Git exata desse artefato, lida junto com o hash. O artefato é o par: o hash canônico não distingue tudo (o bit
    // executável de um arquivo novo), então validação, revisão e conclusão valem só para a mesma árvore.
    public string? ArvoreAtual { get; init; }
    public string? HashValidado { get; init; }
    public string? ArvoreValidada { get; init; }
    public SituacaoDaValidacao? Validacao { get; init; }
    public string? HashRevisado { get; init; }
    public string? ArvoreRevisada { get; init; }
    public bool? RevisaoAprovada { get; init; }

    internal bool Atual(string? hash, string? arvore) =>
        HashAtual is not null && ArvoreAtual is not null && hash == HashAtual && arvore == ArvoreAtual;
    // A última atualização da branch pedida para o commit do merge; nula se ainda não foi pedida.
    public SituacaoDaAcao? Publicacao { get; init; }
}

// O próximo passo da atualização de uma PR atrasada (#423, AD-134). Função pura, como DecisaoDaEsteira: um passo por vez, e um
// reinício decide o mesmo. Sem conflito: validar e publicar. Com conflito: uma rodada do implementador, validação e nova revisão
// do resultado, no mesmo hash. Só se publica o artefato exato que foi validado (e, no conflito, revisado). Nunca há passo de
// merge na principal, de rebase ou de resolver conflito sem revisão.
public static class DecisaoDaAtualizacaoDaPr
{
    // Depois disso, a PR fica com o dono: uma fila que não para de andar não prende a esteira em atualizações sem fim.
    public const int MaximoDeAtualizacoes = 3;

    public static PassoDaAtualizacao Decidir(FatosDaAtualizacaoDaPr fatos)
    {
        ArgumentNullException.ThrowIfNull(fatos);
        if (!fatos.PrDoDante) return Nada("a PR não foi aberta pelo D.A.N.T.E. nesta execução; nada é atualizado");
        if (!fatos.PrAberta) return Nada("a PR não está aberta; nada é atualizado");
        if (fatos.AguardandoDono is { } pendencia) return Nada($"aguardando o dono: {pendencia}");
        if (fatos.CommitAlheio)
            return Pessoa("a branch da PR tem commit que o D.A.N.T.E. não publicou; a atualização fica com o dono");
        return fatos.Etapa switch
        {
            EtapaDaAtualizacao.Nenhuma => Iniciar(fatos),
            EtapaDaAtualizacao.ConflitoEmMigration => Pessoa(
                $"conflito em migration ({Migrations(fatos)}): a esteira não resolve nem gera migration; a branch e a worktree " +
                "ficaram como estavam"),
            EtapaDaAtualizacao.Recusada => Pessoa(Juntar("a integração da branch principal foi recusada", fatos.Motivo)),
            EtapaDaAtualizacao.Incerta => Pessoa(Juntar("a integração da branch principal teve efeito incerto; nada é repetido",
                fatos.Motivo)),
            EtapaDaAtualizacao.Integrada => Integrada(fatos),
            EtapaDaAtualizacao.EmConflito => Conflito(fatos),
            EtapaDaAtualizacao.Concluida => Concluida(fatos),
            _ => Pessoa("etapa da atualização desconhecida")
        };
    }

    private static PassoDaAtualizacao Iniciar(FatosDaAtualizacaoDaPr fatos) => fatos.Situacao switch
    {
        SituacaoFrenteAPrincipal.EmDia => Nada("a PR está em dia com a branch principal"),
        SituacaoFrenteAPrincipal.Desconhecida => Nada("não foi possível ler a PR diante da branch principal"),
        _ when fatos.AtualizacoesPublicadas >= MaximoDeAtualizacoes => Pessoa(
            $"a PR já foi atualizada {fatos.AtualizacoesPublicadas} vezes (limite {MaximoDeAtualizacoes}); a próxima é do dono"),
        SituacaoFrenteAPrincipal.EmConflito => new(TipoDePassoDaAtualizacao.Integrar, "PR em conflito com a branch principal"),
        _ => new(TipoDePassoDaAtualizacao.Integrar, "PR atrasada em relação à branch principal")
    };

    // Sem conflito nada foi escrito por agente: os dois lados já foram revisados. Falta o build e os testes do commit gravado.
    private static PassoDaAtualizacao Integrada(FatosDaAtualizacaoDaPr fatos)
    {
        if (fatos.HashAtual is null || fatos.ArvoreAtual is null)
            return Pessoa("o commit da worktree não é o merge registrado, ou não pôde ser lido; nada é publicado");
        if (fatos.SemDiferenca) return SemDiferenca();
        return Validado(fatos, "integração sem conflito") ?? Publicar(fatos, "integração sem conflito validada");
    }

    // A resolução do conflito: uma rodada só; depois, validação e revisão no hash atual. Qualquer mudança depois delas muda o
    // hash e as pede de novo.
    private static PassoDaAtualizacao Conflito(FatosDaAtualizacaoDaPr fatos)
    {
        if (!fatos.RodadaDoImplementadorFeita)
            return new(TipoDePassoDaAtualizacao.CorrigirConflito, "conflito com a branch principal; uma rodada do implementador");
        if (fatos.FalhaDaRodada is { } falha)
            return Pessoa(Juntar("a rodada do implementador para o conflito não terminou, e não há segunda", falha));
        if (fatos.HashAtual is null || fatos.ArvoreAtual is null)
            return Pessoa("a resolução do conflito não pôde ser lida na worktree");
        if (fatos.SemDiferenca) return SemDiferenca();
        if (Validado(fatos, "resolução do conflito") is { } validacao) return validacao;
        var revisado = fatos.Atual(fatos.HashRevisado, fatos.ArvoreRevisada);
        if (revisado && fatos.RevisaoAprovada is null && fatos.FalhaDaRevisao is { } semVeredito)
            return Pessoa(Juntar("a revisão da resolução terminou sem veredito", semVeredito));
        if (!revisado || fatos.RevisaoAprovada is null)
            return new(TipoDePassoDaAtualizacao.Revisar, "a resolução do conflito mudou o artefato; nova revisão");
        return fatos.RevisaoAprovada == true
            ? new(TipoDePassoDaAtualizacao.Concluir, "resolução revisada e validada no mesmo hash")
            : Pessoa("a revisão recusou a resolução do conflito, e a rodada do implementador já foi usada");
    }

    // O merge resolvido já foi gravado: ele só sai se o conteúdo dele é exatamente o revisado e o validado. Gravado, ele não
    // volta para revisão: qualquer diferença é de uma pessoa.
    private static PassoDaAtualizacao Concluida(FatosDaAtualizacaoDaPr fatos)
    {
        if (fatos.HashAtual is null || fatos.ArvoreAtual is null)
            return Pessoa("o commit da worktree não é o merge resolvido registrado, ou não pôde ser lido; nada é publicado");
        if (fatos.SemDiferenca) return SemDiferenca();
        if (!fatos.Atual(fatos.HashRevisado, fatos.ArvoreRevisada) || fatos.RevisaoAprovada != true)
            return Pessoa("o merge gravado não é o artefato que a revisão aprovou; nada é publicado");
        if (!fatos.Atual(fatos.HashValidado, fatos.ArvoreValidada) || fatos.Validacao != SituacaoDaValidacao.Aprovada)
            return Pessoa("o merge gravado não é o artefato que a validação aprovou; nada é publicado");
        return Publicar(fatos, "conflito resolvido, revisado e validado");
    }

    // Nulo quando o hash atual está validado e aprovado.
    private static PassoDaAtualizacao? Validado(FatosDaAtualizacaoDaPr fatos, string oQue)
    {
        if (fatos.Validacao is null || !fatos.Atual(fatos.HashValidado, fatos.ArvoreValidada))
            return new(TipoDePassoDaAtualizacao.Validar, $"{oQue}: build e testes no hash atual");
        return fatos.Validacao switch
        {
            SituacaoDaValidacao.Aprovada => null,
            SituacaoDaValidacao.Reprovada => Pessoa($"{oQue}: build ou testes reprovados; nada é publicado"),
            SituacaoDaValidacao.Indisponivel => new(TipoDePassoDaAtualizacao.Validar,
                $"{oQue}: a validação não pôde rodar; o host tenta de novo"),
            _ => Pessoa($"{oQue}: o projeto não declara validação de build e testes; nada é publicado sem ela")
        };
    }

    // A atualização da branch pelo gateway, uma vez: pedida, aprovada pela autorização prévia e executada; incerta, só o provedor
    // confirma; recusada ou sem efeito vezes demais, é do dono.
    private static PassoDaAtualizacao Publicar(FatosDaAtualizacaoDaPr fatos, string motivo)
    {
        if (fatos.Publicacao is not { } publicacao) return new(TipoDePassoDaAtualizacao.Publicar, motivo);
        return publicacao.Estado switch
        {
            EstadoDaAprovacaoDeAcao.Pendente or EstadoDaAprovacaoDeAcao.Aprovada =>
                new(TipoDePassoDaAtualizacao.Publicar, motivo, publicacao.Id),
            EstadoDaAprovacaoDeAcao.EmExecucao => new(TipoDePassoDaAtualizacao.Aguardar, "atualização da branch em execução"),
            EstadoDaAprovacaoDeAcao.Executada => Nada("atualização publicada"),
            EstadoDaAprovacaoDeAcao.Incerto when publicacao.Conferencia == ConferenciaDoEfeito.Confirmado => Nada("atualização publicada"),
            EstadoDaAprovacaoDeAcao.Incerto when publicacao.Conferencia == ConferenciaDoEfeito.Pendente =>
                new(TipoDePassoDaAtualizacao.Aguardar, "conferindo no provedor a atualização da branch"),
            EstadoDaAprovacaoDeAcao.Incerto => Pessoa(Juntar("a atualização da branch teve efeito incerto; nada é repetido",
                publicacao.Motivo)),
            EstadoDaAprovacaoDeAcao.Recusada => Pessoa("a atualização da branch foi recusada"),
            _ => publicacao.SemEfeito < DecisaoDaEsteira.MaximoSemEfeito ? new(TipoDePassoDaAtualizacao.Publicar, motivo)
                : Pessoa(Juntar($"a atualização da branch não teve efeito {publicacao.SemEfeito} vezes", publicacao.Motivo))
        };
    }

    private const int MigrationsNoMotivo = 150;

    // As migrations que cabem no motivo e quantas faltam (as que não couberam no motivo e as que nem couberam no evento): o motivo
    // da parada é curto, e a contagem e a explicação nunca podem ser a parte cortada. O limite vale para todo caminho, inclusive o
    // primeiro: um caminho longo demais fica só na contagem, e os seguintes que cabem continuam citados.
    private static string Migrations(FatosDaAtualizacaoDaPr fatos)
    {
        var listadas = new List<string>();
        var tamanho = 0;
        foreach (var migration in fatos.Migrations)
        {
            if (tamanho + migration.Length + 2 > MigrationsNoMotivo) continue;
            listadas.Add(migration);
            tamanho += migration.Length + 2;
        }
        var faltam = fatos.Migrations.Count - listadas.Count + fatos.MigrationsNaoListadas;
        if (listadas.Count == 0) return $"{faltam} arquivo(s)";
        return string.Join(", ", listadas) + (faltam > 0 ? $" e mais {faltam}" : "");
    }

    private static PassoDaAtualizacao SemDiferenca() => Pessoa("depois do merge, a PR não tem mais diferença em relação à branch " +
        "principal (outra PR já trouxe a mesma alteração); nada é publicado, e fechar ou manter a PR é do dono");

    private static PassoDaAtualizacao Nada(string motivo) => new(TipoDePassoDaAtualizacao.Nada, motivo);

    private static PassoDaAtualizacao Pessoa(string motivo) => new(TipoDePassoDaAtualizacao.ChamarPessoa, motivo);

    private static string Juntar(string texto, string? motivo) => string.IsNullOrWhiteSpace(motivo) ? texto : $"{texto}: {motivo}";
}

// O que conta como migration num conflito: um componente de diretório chamado Migrations ou Migration (qualquer caixa), ou o
// snapshot do modelo do EF. Conflito num deles para a atualização: a esteira nunca gera nem mescla migration sozinha.
public static class ArquivosDeMigration
{
    public static bool Eh(string caminho)
    {
        ArgumentNullException.ThrowIfNull(caminho);
        var partes = caminho.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (partes.Length == 0) return false;
        return partes[..^1].Any(parte => parte.Equals("migrations", StringComparison.OrdinalIgnoreCase) ||
                                         parte.Equals("migration", StringComparison.OrdinalIgnoreCase)) ||
               partes[^1].EndsWith("ModelSnapshot.cs", StringComparison.Ordinal);
    }

    public static IReadOnlyList<string> Filtrar(IEnumerable<string> caminhos) => caminhos.Where(Eh).ToArray();
}
