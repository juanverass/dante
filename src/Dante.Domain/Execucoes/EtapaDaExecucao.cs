using Dante.Domain.Agentes;
using Dante.Domain.Comum;
using Dante.Domain.Grupos;

namespace Dante.Domain.Execucoes;

// Parte de uma execução: um processo avulso ou turnos numa sessão de agente. Uma etapa pode levar vários turnos;
// o vínculo com a sessão e o turno que a executam fica aqui. A chave de idempotência (execução:número:tentativa) é
// única no banco e impede dupla conclusão de uma mesma tentativa.
public sealed class EtapaDaExecucao : EntidadeBase
{
    public const int TamanhoMaximoDoModelo = 200;
    public const int TamanhoMaximoDoTurno = 32;

    private static readonly IReadOnlyDictionary<EstadoDaEtapa, EstadoDaEtapa[]> Transicoes =
        new Dictionary<EstadoDaEtapa, EstadoDaEtapa[]>
        {
            [EstadoDaEtapa.Pendente] = [EstadoDaEtapa.Pronta, EstadoDaEtapa.Ignorada, EstadoDaEtapa.Cancelada],
            [EstadoDaEtapa.Pronta] = [EstadoDaEtapa.EmExecucao, EstadoDaEtapa.Ignorada, EstadoDaEtapa.Cancelada],
            [EstadoDaEtapa.EmExecucao] =
            [
                EstadoDaEtapa.AguardandoAprovacao, EstadoDaEtapa.AguardandoEntrada, EstadoDaEtapa.Interrompida,
                EstadoDaEtapa.Concluida, EstadoDaEtapa.Falhou, EstadoDaEtapa.Cancelada
            ],
            [EstadoDaEtapa.AguardandoAprovacao] =
                [EstadoDaEtapa.EmExecucao, EstadoDaEtapa.Interrompida, EstadoDaEtapa.Cancelada],
            [EstadoDaEtapa.AguardandoEntrada] =
                [EstadoDaEtapa.EmExecucao, EstadoDaEtapa.Interrompida, EstadoDaEtapa.Cancelada],
            [EstadoDaEtapa.Interrompida] = [EstadoDaEtapa.Pronta, EstadoDaEtapa.Cancelada],
            [EstadoDaEtapa.Concluida] = [],
            [EstadoDaEtapa.Falhou] = [],
            [EstadoDaEtapa.Cancelada] = [],
            [EstadoDaEtapa.Ignorada] = []
        };

    private EtapaDaExecucao()
    {
    }

    public EtapaDaExecucao(Execucao execucao, int numero, TipoDeEtapa tipo, bool escrita,
        PoliticaDeRetomada politicaDeRetomada, DateTimeOffset criadaEm, AgentKind? agente = null,
        string? modelo = null, string? esforco = null)
    {
        ArgumentNullException.ThrowIfNull(execucao);
        if (execucao.Terminal) throw new InvalidOperationException("Execução encerrada não recebe etapas.");
        if (numero < 1) throw new ArgumentOutOfRangeException(nameof(numero), "Número da etapa deve ser positivo.");
        if (!Enum.IsDefined(tipo)) throw new ArgumentOutOfRangeException(nameof(tipo), "Tipo de etapa inválido.");
        if (!Enum.IsDefined(politicaDeRetomada))
            throw new ArgumentOutOfRangeException(nameof(politicaDeRetomada), "Política de retomada inválida.");
        if (agente is { } valor && !Enum.IsDefined(valor))
            throw new ArgumentOutOfRangeException(nameof(agente), "Agente inválido.");
        // Escrita de execução nova (AD-71, #307): só roda numa worktree reservada, conferida por quem executa
        // (GuardaDeEscrita). Aqui o domínio exige o que vale desde a criação: escrita não é idempotente, então nunca é
        // retomada automaticamente; o checkout principal nunca recebe escrita de execução nova.
        if (escrita && execucao.Nova && politicaDeRetomada == PoliticaDeRetomada.Automatica)
            throw new InvalidOperationException("Etapa de escrita não é retomada automaticamente.");
        IdExecucao = execucao.Id;
        Numero = numero;
        Tipo = tipo;
        Escrita = escrita;
        PoliticaDeRetomada = politicaDeRetomada;
        Agente = agente;
        Modelo = Opcional(modelo, nameof(modelo));
        Esforco = Opcional(esforco, nameof(esforco));
        CriadaEm = criadaEm;
        AtualizarChave();
    }

    // Etapa de um Roteiro (AD-69, #308): o passo, a rodada (0 na implementação e na primeira revisão; cada correção
    // abre a seguinte), o papel e a versão do agente participante congelada na execução. A aprovação humana não tem
    // papel nem agente. O significado de cada passo é fixo: implementar e corrigir escrevem na worktree da execução
    // (retomada só com confirmação); revisar lê (automática); a aprovação não executa processo.
    public static EtapaDaExecucao DoRoteiro(Execucao execucao, int numero, TipoDePassoDoRoteiro passo, int rodada,
        DateTimeOffset criadaEm, string? papel = null, Guid? idVersaoDoAgente = null, AgentKind? agente = null,
        string? modelo = null, string? esforco = null)
    {
        ArgumentNullException.ThrowIfNull(execucao);
        if (execucao.Tipo != TipoDeExecucao.Roteiro) throw new InvalidOperationException("Passo de roteiro só num Roteiro.");
        if (!Enum.IsDefined(passo)) throw new ArgumentOutOfRangeException(nameof(passo), "Passo inválido.");
        if (rodada < 0) throw new ArgumentOutOfRangeException(nameof(rodada), "Rodada inválida.");
        var humana = passo == TipoDePassoDoRoteiro.AprovacaoHumana;
        if (humana != (papel is null) || humana != (idVersaoDoAgente is null) || idVersaoDoAgente == Guid.Empty)
            throw new ArgumentException("Passo de agente exige papel e versão do agente; a aprovação humana, nenhum.",
                nameof(papel));
        var escreve = passo is TipoDePassoDoRoteiro.Implementar or TipoDePassoDoRoteiro.Corrigir;
        var etapa = new EtapaDaExecucao(execucao, numero, humana ? TipoDeEtapa.AprovacaoHumana : TipoDeEtapa.TurnoDeAgente,
            escreve, escreve ? PoliticaDeRetomada.ComConfirmacao : PoliticaDeRetomada.Automatica, criadaEm, agente, modelo,
            esforco)
        {
            Passo = passo,
            Rodada = rodada,
            Papel = papel,
            IdVersaoDoAgente = idVersaoDoAgente
        };
        return etapa;
    }

    // Unidade do plano aprovado de uma Coordenada (AD-75, #310), materializada por PlanoDaCoordenacao.Materializar: o
    // número segue a ordem topológica do plano, o papel e a versão são os do participante no snapshot da execução
    // (nunca os atuais do cadastro) e a etapa é de leitura, retomada automaticamente. Não roda processo próprio: é
    // executada por uma delegação consulta.v1 ao participante.
    internal static EtapaDaExecucao DaUnidade(Execucao execucao, int numero, PlanoDaCoordenacao plano, string unidade,
        ParticipanteDaExecucao destinatario, DateTimeOffset criadaEm)
    {
        ArgumentNullException.ThrowIfNull(execucao);
        ArgumentNullException.ThrowIfNull(plano);
        ArgumentNullException.ThrowIfNull(destinatario);
        if (execucao.Tipo != TipoDeExecucao.Coordenada || plano.IdExecucao != execucao.Id ||
            destinatario.IdExecucao != execucao.Id)
            throw new InvalidOperationException("Unidade de plano só na própria Coordenada, com participante dela.");
        if (string.IsNullOrWhiteSpace(unidade)) throw new ArgumentException("Unidade obrigatória.", nameof(unidade));
        return new EtapaDaExecucao(execucao, numero, TipoDeEtapa.UnidadeDoPlano, false, PoliticaDeRetomada.Automatica,
            criadaEm)
        {
            IdPlano = plano.Id,
            Unidade = unidade,
            Papel = destinatario.Papel,
            IdVersaoDoAgente = destinatario.IdVersaoDoAgente
        };
    }

    // Síntese do coordenador de uma Coordenada (AD-75, D7, #310 PR 3): turno da versão congelada do coordenador, de
    // leitura, depois das unidades do plano. Leva o papel e a versão do coordenador no snapshot (nunca os atuais do
    // cadastro); é o que a distingue do planejamento, que é um turno do coordenador sem papel. Não é unidade de plano.
    public static EtapaDaExecucao DaSintese(Execucao execucao, int numero, CoordenacaoDaExecucao coordenacao,
        ParticipanteDaExecucao coordenador, DateTimeOffset criadaEm, AgentKind agente, string? modelo = null,
        string? esforco = null)
    {
        ArgumentNullException.ThrowIfNull(execucao);
        ArgumentNullException.ThrowIfNull(coordenacao);
        ArgumentNullException.ThrowIfNull(coordenador);
        if (execucao.Tipo != TipoDeExecucao.Coordenada || coordenacao.IdExecucao != execucao.Id ||
            coordenador.IdExecucao != execucao.Id || coordenador.Papel != coordenacao.PapelDoCoordenador)
            throw new InvalidOperationException("Síntese só na própria Coordenada, pelo coordenador congelado nela.");
        return new EtapaDaExecucao(execucao, numero, TipoDeEtapa.TurnoDeAgente, false, PoliticaDeRetomada.Automatica,
            criadaEm, agente, modelo, esforco)
        {
            Papel = coordenador.Papel,
            IdVersaoDoAgente = coordenador.IdVersaoDoAgente
        };
    }

    public Guid? IdPlano { get; private set; }
    // Identificador da unidade dentro do plano (u1, pesquisa…), único por plano.
    public string? Unidade { get; private set; }

    public TipoDePassoDoRoteiro? Passo { get; private set; }
    public int? Rodada { get; private set; }
    public string? Papel { get; private set; }
    public Guid? IdVersaoDoAgente { get; private set; }

    public Guid IdExecucao { get; private set; }
    public int Numero { get; private set; }
    public TipoDeEtapa Tipo { get; private set; }
    public EstadoDaEtapa Estado { get; private set; } = EstadoDaEtapa.Pendente;
    // Se altera repositório. Em execução nova, só numa worktree reservada e pronta da própria execução (AD-71).
    public bool Escrita { get; private set; }
    public PoliticaDeRetomada PoliticaDeRetomada { get; private set; }
    public int Tentativa { get; private set; } = 1;
    public string ChaveDeIdempotencia { get; private set; } = "";
    public AgentKind? Agente { get; private set; }
    public string? Modelo { get; private set; }
    public string? Esforco { get; private set; }
    public Guid? IdSessaoDeAgente { get; private set; }
    // Código T… do turno que executa a etapa na sessão vinculada.
    public string? IdTurno { get; private set; }
    public int? CodigoDeSaida { get; private set; }
    public string? Erro { get; private set; }
    public string? Motivo { get; private set; }
    public DateTimeOffset CriadaEm { get; private set; }
    public DateTimeOffset? IniciadaEm { get; private set; }
    public DateTimeOffset? EncerradaEm { get; private set; }

    public bool Terminal => Transicoes[Estado].Length == 0;

    public static bool PodeTransitar(EstadoDaEtapa de, EstadoDaEtapa para) => Transicoes[de].Contains(para);

    // requeridas: as etapas apontadas pelas dependências desta; todas precisam estar concluídas.
    public void TornarPronta(IEnumerable<EtapaDaExecucao> requeridas)
    {
        ArgumentNullException.ThrowIfNull(requeridas);
        foreach (var requerida in requeridas)
        {
            if (requerida.IdExecucao != IdExecucao)
                throw new InvalidOperationException("Dependência de outra execução.");
            if (requerida.Estado != EstadoDaEtapa.Concluida)
                throw new InvalidOperationException($"A etapa {requerida.Numero} ainda não foi concluída.");
        }
        Transitar(EstadoDaEtapa.Pronta);
    }

    public void Iniciar(DateTimeOffset quando)
    {
        Transitar(EstadoDaEtapa.EmExecucao);
        IniciadaEm ??= quando;
    }

    public void AguardarAprovacao() => Transitar(EstadoDaEtapa.AguardandoAprovacao);

    public void AguardarEntrada() => Transitar(EstadoDaEtapa.AguardandoEntrada);

    // Fim de uma espera de aprovação ou de entrada: a etapa volta a executar.
    public void Continuar()
    {
        if (Estado is not (EstadoDaEtapa.AguardandoAprovacao or EstadoDaEtapa.AguardandoEntrada))
            throw Invalida(EstadoDaEtapa.EmExecucao);
        Transitar(EstadoDaEtapa.EmExecucao);
    }

    // Uma etapa de turno é executada numa sessão do mesmo ledger; o turno é o que está em curso nela.
    public void VincularSessao(SessaoDeAgente sessao, string? idTurno)
    {
        ArgumentNullException.ThrowIfNull(sessao);
        if (Tipo != TipoDeEtapa.TurnoDeAgente)
            throw new InvalidOperationException("Só etapas de turno de agente são executadas numa sessão.");
        if (Terminal) throw new InvalidOperationException("Etapa encerrada não recebe sessão.");
        if (sessao.Terminal) throw new InvalidOperationException("Sessão encerrada não executa etapas.");
        if (idTurno is not null && (string.IsNullOrWhiteSpace(idTurno) || idTurno.Length > TamanhoMaximoDoTurno))
            throw new ArgumentException("Turno inválido.", nameof(idTurno));
        IdSessaoDeAgente = sessao.Id;
        IdTurno = idTurno;
    }

    public void Concluir(int? codigoDeSaida, DateTimeOffset quando)
    {
        Transitar(EstadoDaEtapa.Concluida);
        CodigoDeSaida = codigoDeSaida;
        EncerradaEm = quando;
    }

    public void Falhar(string erro, int? codigoDeSaida, DateTimeOffset quando)
    {
        var texto = Execucao.TextoCortado(erro, Execucao.TamanhoMaximoDoTexto, nameof(erro));
        Transitar(EstadoDaEtapa.Falhou);
        Erro = texto;
        CodigoDeSaida = codigoDeSaida;
        EncerradaEm = quando;
    }

    public void Cancelar(string? motivo, int? codigoDeSaida, DateTimeOffset quando)
    {
        Transitar(EstadoDaEtapa.Cancelada, Execucao.TextoOpcional(motivo));
        CodigoDeSaida = codigoDeSaida;
        EncerradaEm = quando;
    }

    public void Interromper(string motivo) =>
        Transitar(EstadoDaEtapa.Interrompida, Execucao.TextoCortado(motivo, Execucao.TamanhoMaximoDoTexto, nameof(motivo)));

    // motivo: por que a etapa não será executada (por exemplo, unidade substituída por uma revisão do plano).
    public void Ignorar(string? motivo = null) => Transitar(EstadoDaEtapa.Ignorada, Execucao.TextoOpcional(motivo));

    // Retomada de uma etapa interrompida: nova tentativa, nova chave; o resultado da anterior não é reaproveitado.
    public void Retomar()
    {
        Transitar(EstadoDaEtapa.Pronta);
        Tentativa++;
        IdTurno = null;
        AtualizarChave();
    }

    // Volta à fila de uma etapa interrompida sem nova tentativa (#511, AD-168): o provider recusou a credencial da sessão, o que não
    // é desfecho da etapa, então a tentativa e a chave de idempotência continuam as mesmas.
    public void VoltarAFila()
    {
        if (Estado != EstadoDaEtapa.Interrompida) throw Invalida(EstadoDaEtapa.Pronta);
        Transitar(EstadoDaEtapa.Pronta);
        IdTurno = null;
    }

    private void Transitar(EstadoDaEtapa para, string? motivo = null)
    {
        if (!PodeTransitar(Estado, para)) throw Invalida(para);
        Estado = para;
        Motivo = motivo;
    }

    private TransicaoInvalidaException Invalida(EstadoDaEtapa para) => new("etapa", Estado.ToString(), para.ToString());

    private void AtualizarChave() => ChaveDeIdempotencia = $"{IdExecucao:N}:{Numero}:{Tentativa}";

    private static string? Opcional(string? valor, string parametro)
    {
        if (string.IsNullOrWhiteSpace(valor)) return null;
        if (valor.Length > TamanhoMaximoDoModelo) throw new ArgumentException("Texto excede o tamanho máximo.", parametro);
        return valor;
    }
}
