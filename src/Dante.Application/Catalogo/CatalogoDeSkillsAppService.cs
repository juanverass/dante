using Dante.Domain.Catalogo;

namespace Dante.Application.Catalogo;

// Catálogo de skills (AD-115) sobre o módulo catalogo (AD-102): cada operação é uma transação só deste módulo. A pasta é
// lida pelo leitor (que recusa link, caminho para fora, arquivo grande, script e binário) e o conteúdo é validado pelo
// domínio (cabeçalho, caminhos, tamanhos e credencial pela InspecaoDeCredenciais). Interno: quem usa depende de
// ICatalogoDeSkillsAppService, composto só com o módulo ligado (ServicosDeCatalogo.AddCasosDeUsoDeCatalogo).
internal sealed class CatalogoDeSkillsAppService(
    ILeitorDeDiretorioDeSkill leitor,
    ISkillRepository skills,
    IVersaoDaSkillRepository versoes,
    IAtivacaoDeVersaoDaSkillRepository ativacoes,
    IUnitOfWorkDaCatalogo unidade,
    TimeProvider? relogio = null) : ICatalogoDeSkillsAppService
{
    private readonly TimeProvider relogio = relogio ?? TimeProvider.System;

    public async Task<ImportacaoDeSkillDto> ImportarAsync(string diretorio, long idDoAutor,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(diretorio)) throw new ArgumentException("Informe a pasta da skill.");
        var lido = await leitor.LerAsync(diretorio, cancellationToken);
        ConteudoDaSkill conteudo;
        try
        {
            conteudo = FormatoSkillMd.Ler(lido.SkillMd, lido.Arquivos);
        }
        catch (ArgumentException exception)
        {
            // A mensagem do domínio é para o usuário; o nome do parâmetro não.
            throw new ArgumentException(exception.ParamName is { } parametro
                ? exception.Message.Replace($" (Parameter '{parametro}')", "", StringComparison.Ordinal)
                : exception.Message);
        }
        var hash = conteudo.Hash();
        var agora = relogio.GetUtcNow();
        var skill = await skills.ObterPorNomeAsync(conteudo.Nome, cancellationToken);
        if (skill is null)
        {
            skill = new Skill(conteudo.Nome, idDoAutor, agora);
            var primeira = skill.NovaVersao(conteudo, idDoAutor, agora);
            await skills.AdicionarAsync(skill, cancellationToken);
            await versoes.AdicionarAsync(primeira, cancellationToken);
            await unidade.SalvarAlteracoesAsync(cancellationToken);
            return new ImportacaoDeSkillDto(Dto(skill, [primeira], [], detalhado: false), primeira.Numero, hash, VersaoCriada: true);
        }
        var existentes = await versoes.ListarDaSkillAsync(skill.Id, cancellationToken);
        if (existentes.FirstOrDefault(versao => versao.HashDoConteudo == hash) is { } igual)
            return new ImportacaoDeSkillDto(Dto(skill, existentes, [], detalhado: false), igual.Numero, hash, VersaoCriada: false);
        var versao = skill.NovaVersao(conteudo, idDoAutor, agora);
        await versoes.AdicionarAsync(versao, cancellationToken);
        skills.Atualizar(skill);
        await unidade.SalvarAlteracoesAsync(cancellationToken);
        return new ImportacaoDeSkillDto(Dto(skill, [.. existentes, versao], [], detalhado: false), versao.Numero, hash,
            VersaoCriada: true);
    }

    public async Task<SkillDto?> ObterAsync(string nome, CancellationToken cancellationToken = default)
    {
        var skill = await skills.ObterPorNomeAsync(Nome(nome), cancellationToken);
        return skill is null ? null : await DtoAsync(skill, detalhado: true, cancellationToken);
    }

    public async Task<IReadOnlyList<SkillDto>> ListarAsync(CancellationToken cancellationToken = default)
    {
        var lista = new List<SkillDto>();
        // Um nome gravado que não passa mais na validação (credencial inclusive) não é exibido.
        foreach (var skill in (await skills.ListarAsync(cancellationToken)).Where(skill => Skill.NomeValido(skill.Nome))
                     .OrderBy(skill => skill.Nome, StringComparer.Ordinal))
            lista.Add(await DtoAsync(skill, detalhado: false, cancellationToken));
        return lista;
    }

    public async Task<SkillDto> AtivarAsync(string nome, int numeroDaVersao, string hashConfirmado, long idDoAutor,
        CancellationToken cancellationToken = default)
    {
        var skill = await ExistenteAsync(nome, cancellationToken);
        var versao = (await versoes.ListarDaSkillAsync(skill.Id, cancellationToken))
            .SingleOrDefault(item => item.Numero == numeroDaVersao)
            ?? throw new InvalidOperationException($"A skill {skill.Nome} não tem a versão {numeroDaVersao}.");
        // O domínio relê a versão gravada pelas validações atuais: credencial que tenha entrado por fora não é liberada.
        var ativacao = skill.Ativar(versao, hashConfirmado, idDoAutor, relogio.GetUtcNow());
        await ativacoes.AdicionarAsync(ativacao, cancellationToken);
        skills.Atualizar(skill);
        await unidade.SalvarAlteracoesAsync(cancellationToken);
        return await DtoAsync(skill, detalhado: false, cancellationToken);
    }

    public async Task<SkillDto> DesativarAsync(string nome, CancellationToken cancellationToken = default)
    {
        var skill = await ExistenteAsync(nome, cancellationToken);
        skill.Desativar(relogio.GetUtcNow());
        skills.Atualizar(skill);
        await unidade.SalvarAlteracoesAsync(cancellationToken);
        return await DtoAsync(skill, detalhado: false, cancellationToken);
    }

    private async Task<Skill> ExistenteAsync(string nome, CancellationToken cancellationToken) =>
        await skills.ObterPorNomeAsync(Nome(nome), cancellationToken)
        ?? throw new InvalidOperationException($"A skill {Nome(nome)} não existe.");

    private static string Nome(string? nome)
    {
        var normalizado = nome?.Trim().ToLowerInvariant();
        if (!Skill.NomeValido(normalizado))
            throw new ArgumentException(
                $"Nome de skill inválido: use de 2 a {Skill.TamanhoMaximoDoNome} caracteres minúsculos (letras, números e -), " +
                "começando por letra.");
        return normalizado!;
    }

    private async Task<SkillDto> DtoAsync(Skill skill, bool detalhado, CancellationToken cancellationToken)
    {
        var lidas = await versoes.ListarDaSkillAsync(skill.Id, cancellationToken);
        var decisoes = detalhado ? await ativacoes.ListarDaSkillAsync(skill.Id, cancellationToken) : [];
        return Dto(skill, lidas, decisoes, detalhado);
    }

    private static SkillDto Dto(Skill skill, IReadOnlyList<VersaoDaSkill> lidas, IReadOnlyList<AtivacaoDeVersaoDaSkill> decisoes,
        bool detalhado)
    {
        var porId = lidas.ToDictionary(versao => versao.Id, versao => Versao(versao, skill.Nome));
        return new SkillDto
        {
            Id = skill.Id,
            Nome = skill.Nome,
            Estado = skill.Estado,
            NumeroDaVersaoAtual = skill.NumeroDaVersaoAtual,
            NumeroDaVersaoAtiva = skill.NumeroDaVersaoAtiva,
            Disponivel = skill.Disponivel,
            CriadaEm = skill.CriadaEm,
            AtualizadaEm = skill.AtualizadaEm,
            VersaoAtual = skill.IdVersaoAtual is { } atual ? porId.GetValueOrDefault(atual) : null,
            VersaoAtiva = skill.IdVersaoAtiva is { } ativa ? porId.GetValueOrDefault(ativa) : null,
            Versoes = detalhado ? porId.Values.OrderByDescending(versao => versao.Numero).ToArray() : [],
            Ativacoes = decisoes.OrderByDescending(decisao => decisao.Em)
                .Select(decisao => new AtivacaoDaSkillDto(decisao.NumeroDaVersao, decisao.HashAprovado, decisao.IdDoAutor,
                    decisao.Em)).ToArray()
        };
    }

    private static VersaoDaSkillDto Versao(VersaoDaSkill versao, string nomeDaSkill)
    {
        // Metadado só sai de conteúdo íntegro: a descrição de uma versão recusada pelas validações atuais (credencial
        // inclusive) não é exibida, nem a coluna gravada.
        var conteudo = versao.LerIntegro(nomeDaSkill);
        return new VersaoDaSkillDto(versao.Id, versao.Numero, conteudo?.Descricao, versao.HashDoConteudo, conteudo is not null,
            conteudo?.Arquivos.Select(arquivo => arquivo.Nome).ToArray() ?? [], versao.IdDoAutor, versao.CriadaEm);
    }
}
