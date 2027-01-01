namespace Dante.Application.Planilhas;

// O cadastro de planilhas como uma execução automática de um projeto o vê (#430, AD-130): só as planilhas concedidas ao projeto. A
// planilha de outro projeto e a inexistente dão a mesma resposta (nula), então a recusa de quem resolve é a mesma. Só leitura: a
// execução automática não cadastra, não anota nem remove nada.
internal sealed class CadastroDoProjeto(ICadastroDePlanilhas cadastro, string projeto) : ICadastroDePlanilhas
{
    public async Task<IReadOnlyList<PlanilhaCadastradaDto>> ListarAsync(CancellationToken cancellationToken = default) =>
        (await cadastro.ListarAsync(cancellationToken)).Where(Concedida).ToArray();

    public async Task<PlanilhaCadastradaDto?> ObterAsync(string alias, CancellationToken cancellationToken = default) =>
        await cadastro.ObterAsync(alias, cancellationToken) is { } planilha && Concedida(planilha) ? planilha : null;

    public Task SalvarAsync(PlanilhaCadastradaDto planilha, CancellationToken cancellationToken = default) => throw SomenteLeitura();

    public Task<PlanilhaCadastradaDto> AtualizarAsync(string alias,
        Func<IReadOnlyList<PlanilhaCadastradaDto>, PlanilhaCadastradaDto> atualizar, CancellationToken cancellationToken = default) =>
        throw SomenteLeitura();

    public Task<bool> RemoverAsync(string alias, CancellationToken cancellationToken = default) => throw SomenteLeitura();

    private bool Concedida(PlanilhaCadastradaDto planilha) => planilha.Projetos.Contains(projeto, StringComparer.Ordinal);

    private static FalhaDePlanilhaException SomenteLeitura() => new(MotivoDaFalhaDePlanilha.NaoSuportada,
        "Execução automática não altera o cadastro de planilhas.");
}
