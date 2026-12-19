using Dante.Application.SegurancaDoBrain;
using Dante.Domain.Automacao;

namespace Dante.Application.Automacao;

// Cadastro versionado de rotinas (AD-118) sobre o módulo automacao (AD-102): cada operação é uma transação só deste
// módulo. Projeto operacional e destinatário são Ids de outros módulos, conferidos por quem dispara (#427); aqui não há
// chamada entre módulos. O modelo da demanda nunca guarda credencial: recusado ao salvar e conferido de novo ao ativar.
// Interno: quem usa o cadastro depende de ICadastroDeRotinasAppService, composto só com o módulo ligado
// (ServicosDeAutomacao.AddCasosDeUsoDeAutomacao).
internal sealed class CadastroDeRotinasAppService(
    IRotinaRepository rotinas,
    IVersaoDaRotinaRepository versoes,
    IAtivacaoDeVersaoDaRotinaRepository ativacoes,
    IUnitOfWorkDaAutomacao unidade,
    TimeProvider? relogio = null) : ICadastroDeRotinasAppService
{
    private readonly TimeProvider relogio = relogio ?? TimeProvider.System;

    public async Task<RotinaDto> CriarAsync(NovaRotinaDto nova, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(nova);
        var nome = Nome(nova.Nome);
        if (await rotinas.ObterPorNomeAsync(nome, cancellationToken) is { } existente)
            throw new InvalidOperationException(existente.Estado == EstadoDaRotina.Arquivada
                ? $"O nome {nome} pertenceu a uma rotina arquivada e não é reutilizado."
                : $"Já existe uma rotina {nome}.");
        var agora = relogio.GetUtcNow();
        var configuracao = Configuracao(nova.Configuracao, agora);
        var rotina = new Rotina(nome, nova.IdDoAutor, agora);
        var versao = rotina.NovaVersao(configuracao, nova.IdDoAutor, agora);
        await rotinas.AdicionarAsync(rotina, cancellationToken);
        await versoes.AdicionarAsync(versao, cancellationToken);
        await unidade.SalvarAlteracoesAsync(cancellationToken);
        return Dto(rotina, [versao], [], detalhado: false);
    }

    public async Task<RotinaDto?> ObterAsync(string nome, CancellationToken cancellationToken = default)
    {
        var rotina = await rotinas.ObterPorNomeAsync(Nome(nome), cancellationToken);
        return rotina is null ? null : await DtoAsync(rotina, detalhado: true, cancellationToken);
    }

    public async Task<IReadOnlyList<RotinaDto>> ListarAsync(bool incluirArquivadas = false,
        CancellationToken cancellationToken = default)
    {
        var lista = new List<RotinaDto>();
        foreach (var rotina in (await rotinas.ListarAsync(incluirArquivadas, cancellationToken))
                     .OrderBy(rotina => rotina.Nome, StringComparer.Ordinal))
            lista.Add(await DtoAsync(rotina, detalhado: false, cancellationToken));
        return lista;
    }

    public async Task<RotinaDto> EditarAsync(string nome, ConfiguracaoDaRotinaDto configuracao, long idDoAutor,
        CancellationToken cancellationToken = default)
    {
        var rotina = await ExistenteAsync(nome, cancellationToken);
        if (rotina.Estado == EstadoDaRotina.Arquivada)
            throw new InvalidOperationException($"A rotina {rotina.Nome} está arquivada e não recebe versões.");
        var agora = relogio.GetUtcNow();
        var nova = Configuracao(configuracao, agora);
        var atual = (await versoes.ListarDaRotinaAsync(rotina.Id, cancellationToken))
            .SingleOrDefault(versao => versao.Id == rotina.IdVersaoAtual);
        if (atual?.HashDaConfiguracao == nova.Hash())
            throw new InvalidOperationException($"Nada mudou na configuração de {rotina.Nome}; nenhuma versão criada.");
        var versao = rotina.NovaVersao(nova, idDoAutor, agora);
        await versoes.AdicionarAsync(versao, cancellationToken);
        rotinas.Atualizar(rotina);
        await unidade.SalvarAlteracoesAsync(cancellationToken);
        return await DtoAsync(rotina, detalhado: false, cancellationToken);
    }

    public async Task<RotinaDto> AtivarAsync(string nome, int numeroDaVersao, string hashConfirmado, long idDoAutor,
        CancellationToken cancellationToken = default)
    {
        var rotina = await ExistenteAsync(nome, cancellationToken);
        var versao = (await versoes.ListarDaRotinaAsync(rotina.Id, cancellationToken))
            .SingleOrDefault(item => item.Numero == numeroDaVersao)
            ?? throw new InvalidOperationException($"A rotina {rotina.Nome} não tem a versão {numeroDaVersao}.");
        // A versão gravada é conferida de novo: uma credencial nunca é liberada, mesmo que tenha entrado por fora.
        if (versao.Ler() is { } configuracao && ContemCredencial(configuracao.Modelo))
            throw new InvalidOperationException(
                $"A versão {numeroDaVersao} da rotina {rotina.Nome} tem possível credencial no modelo; nada foi ativado.");
        var ativacao = rotina.Ativar(versao, hashConfirmado, idDoAutor, relogio.GetUtcNow());
        await ativacoes.AdicionarAsync(ativacao, cancellationToken);
        rotinas.Atualizar(rotina);
        await unidade.SalvarAlteracoesAsync(cancellationToken);
        return await DtoAsync(rotina, detalhado: false, cancellationToken);
    }

    public Task<RotinaDto> PausarAsync(string nome, CancellationToken cancellationToken = default) =>
        TransitarAsync(nome, (rotina, quando) => rotina.Pausar(quando), cancellationToken);

    public Task<RotinaDto> RetomarAsync(string nome, CancellationToken cancellationToken = default) =>
        TransitarAsync(nome, (rotina, quando) => rotina.Retomar(quando), cancellationToken);

    public Task<RotinaDto> ArquivarAsync(string nome, CancellationToken cancellationToken = default) =>
        TransitarAsync(nome, (rotina, quando) => rotina.Arquivar(quando), cancellationToken);

    private async Task<RotinaDto> TransitarAsync(string nome, Action<Rotina, DateTimeOffset> transicao,
        CancellationToken cancellationToken)
    {
        var rotina = await ExistenteAsync(nome, cancellationToken);
        transicao(rotina, relogio.GetUtcNow());
        rotinas.Atualizar(rotina);
        await unidade.SalvarAlteracoesAsync(cancellationToken);
        return await DtoAsync(rotina, detalhado: false, cancellationToken);
    }

    private async Task<Rotina> ExistenteAsync(string nome, CancellationToken cancellationToken) =>
        await rotinas.ObterPorNomeAsync(Nome(nome), cancellationToken)
        ?? throw new InvalidOperationException($"A rotina {Nome(nome)} não existe.");

    private static ConfiguracaoDaRotina Configuracao(ConfiguracaoDaRotinaDto? entrada, DateTimeOffset agora)
    {
        ArgumentNullException.ThrowIfNull(entrada);
        ArgumentNullException.ThrowIfNull(entrada.Gatilho);
        var modelo = new ModeloDaDemanda(entrada.TituloDaDemanda, entrada.InstrucoesDaDemanda);
        if (ContemCredencial(modelo))
            throw new ArgumentException(
                "Possível credencial no modelo da demanda. Credenciais nunca entram em rotinas; use uma referência secret://.");
        ConfiguracaoDaRotina configuracao;
        try
        {
            configuracao = new ConfiguracaoDaRotina(entrada.IdProjetoOperacional, entrada.TipoDoDestinatario,
                entrada.IdDestinatario, modelo, entrada.Gatilho,
                new LimitesDaRotina(entrada.ExecucoesPorDia, entrada.CustoEmVagas, entrada.ValidaAte), entrada.PoliticaDeAtraso);
        }
        catch (ArgumentException exception)
        {
            // A mensagem do domínio é para o usuário; o nome do parâmetro não.
            throw new ArgumentException(exception.ParamName is { } parametro
                ? exception.Message.Replace($" (Parameter '{parametro}')", "", StringComparison.Ordinal)
                : exception.Message);
        }
        if (configuracao.Limites.ValidaAte is { } fim && fim <= agora)
            throw new ArgumentException("A validade informada já terminou.");
        return configuracao;
    }

    private static bool ContemCredencial(ModeloDaDemanda modelo) =>
        ProtecaoDeSegredos.ContemSegredo(modelo.Titulo) || ProtecaoDeSegredos.ContemSegredo(modelo.Instrucoes);

    private static string Nome(string? nome)
    {
        if (ProtecaoDeSegredos.ContemSegredo(nome))
            throw new ArgumentException("Possível credencial no nome da rotina.");
        var normalizado = nome?.Trim().ToLowerInvariant();
        if (!Rotina.NomeValido(normalizado))
            throw new ArgumentException(
                "Nome de rotina inválido: use de 2 a 31 caracteres minúsculos (letras, números e -), começando por letra.");
        return normalizado!;
    }

    private async Task<RotinaDto> DtoAsync(Rotina rotina, bool detalhado, CancellationToken cancellationToken)
    {
        var lidas = await versoes.ListarDaRotinaAsync(rotina.Id, cancellationToken);
        var decisoes = detalhado ? await ativacoes.ListarDaRotinaAsync(rotina.Id, cancellationToken) : [];
        return Dto(rotina, lidas, decisoes, detalhado);
    }

    private static RotinaDto Dto(Rotina rotina, IReadOnlyList<VersaoDaRotina> lidas,
        IReadOnlyList<AtivacaoDeVersaoDaRotina> decisoes, bool detalhado)
    {
        var porId = lidas.ToDictionary(versao => versao.Id, Versao);
        return new RotinaDto
        {
            Id = rotina.Id,
            Nome = rotina.Nome,
            Estado = rotina.Estado,
            NumeroDaVersaoAtual = rotina.NumeroDaVersaoAtual,
            NumeroDaVersaoAtiva = rotina.NumeroDaVersaoAtiva,
            Disparavel = rotina.Disparavel,
            CriadaEm = rotina.CriadaEm,
            AtualizadaEm = rotina.AtualizadaEm,
            VersaoAtual = rotina.IdVersaoAtual is { } atual ? porId.GetValueOrDefault(atual) : null,
            VersaoAtiva = rotina.IdVersaoAtiva is { } ativa ? porId.GetValueOrDefault(ativa) : null,
            Versoes = detalhado ? porId.Values.OrderByDescending(versao => versao.Numero).ToArray() : [],
            Ativacoes = decisoes.OrderByDescending(decisao => decisao.Em)
                .Select(decisao => new AtivacaoDaRotinaDto(decisao.NumeroDaVersao, decisao.HashAprovado, decisao.IdDoAutor,
                    decisao.Em)).ToArray()
        };
    }

    private static VersaoDaRotinaDto Versao(VersaoDaRotina versao) => new(versao.Id, versao.Numero,
        versao.HashDaConfiguracao, versao.Integra, versao.Ler(), versao.IdDoAutor, versao.CriadaEm);
}
