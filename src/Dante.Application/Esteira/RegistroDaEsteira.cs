using Dante.Application.Execucoes;
using Dante.Domain.Agentes;
using Dante.Domain.Execucoes;

namespace Dante.Application.Esteira;

// Grava no ledger os marcos que o relatório da operação lê (#478, AD-153): a vida da esteira neste Worker, as vagas de cada provedor e
// cada mudança do motivo da seleção. Nada em arquivo local. Só a mudança é gravada, comparada com o último marco do banco: o que falhou
// ao gravar é tentado de novo na volta seguinte, e um reinício não repete o que já está lá.
// As vagas de sessão de um provedor neste Boot, e quantas a conta reserva para pedidos de pessoas (o contínuo não as usa).
public sealed record CapacidadeDoProvedor(AgentKind Provedor, int Vagas, int Reserva = 0);

public interface IRegistroDaEsteira
{
    Task IniciarAsync(Guid boot, IReadOnlyList<CapacidadeDoProvedor> capacidades, DateTimeOffset quando,
        CancellationToken cancellationToken = default);

    Task PresencaAsync(Guid boot, DateTimeOffset quando, CancellationToken cancellationToken = default);

    Task EncerrarAsync(Guid boot, DateTimeOffset quando, CancellationToken cancellationToken = default);

    // As causas da seleção de um projeto, gravadas juntas no mesmo instante. Verdadeiro quando gravou uma mudança.
    Task<bool> RegistrarSelecaoAsync(string alias, Guid? idAutorizacao, IReadOnlyList<CausaDaSelecao> causas, DateTimeOffset quando,
        CancellationToken cancellationToken = default);

    // A espera de uma Issue da esteira vista no instante dado, pelos provedores aptos ao trabalho dela. Verdadeiro quando gravou uma
    // mudança. Comparada com o que valia naquele instante, então a espera vista numa volta e gravada em outra entra no seu lugar.
    Task<bool> RegistrarEsperaAsync(IssueDaEsteira issue, MotivoDaOciosidade motivo, IReadOnlyCollection<AgentKind> provedores,
        DateTimeOffset quando, CancellationToken cancellationToken = default);

    // Os projetos cuja última seleção gravada não é SemAutorizacao: os que o banco ainda dá em operação.
    Task<IReadOnlyList<string>> ProjetosEmOperacaoAsync(CancellationToken cancellationToken = default);

    // Os projetos que saíram da operação (sem autorização em vigor) passam a SemAutorizacao: o motivo de antes não vale para depois.
    Task EncerrarSelecoesAsync(IReadOnlyCollection<string> emVigor, DateTimeOffset quando, CancellationToken cancellationToken = default);

    // O CI verde confirmado no head publicado, uma vez por PR e head: a reconsulta não duplica.
    Task<bool> RegistrarCiVerdeAsync(IssueDaEsteira issue, int pullRequest, string head, DateTimeOffset quando,
        CancellationToken cancellationToken = default);
}

public static class RegistroDaEsteiraExtensions
{
    // Uma causa só, para todos os provedores dela.
    public static Task<bool> RegistrarSelecaoAsync(this IRegistroDaEsteira registro, string alias, Guid? idAutorizacao,
        MotivoDaOciosidade motivo, bool comTrabalho, IReadOnlyList<AgentKind> provedores, DateTimeOffset quando,
        CancellationToken cancellationToken = default) =>
        registro.RegistrarSelecaoAsync(alias, idAutorizacao, [new CausaDaSelecao(motivo, comTrabalho, provedores)], quando, cancellationToken);
}

public sealed class RegistroDaEsteira(IMarcoDaEsteiraRepository marcos, IUnitOfWorkDaOrquestracao unidade) : IRegistroDaEsteira
{
    public async Task IniciarAsync(Guid boot, IReadOnlyList<CapacidadeDoProvedor> capacidades, DateTimeOffset quando,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(capacidades);
        await marcos.AdicionarAsync(MarcoDaEsteira.Inicio(boot, quando), cancellationToken);
        foreach (var (provedor, vagas, reserva) in capacidades)
            await marcos.AdicionarAsync(MarcoDaEsteira.Capacidade(boot, provedor, vagas, quando, reserva), cancellationToken);
        await unidade.SalvarAlteracoesAsync(cancellationToken);
    }

    public async Task PresencaAsync(Guid boot, DateTimeOffset quando, CancellationToken cancellationToken = default)
    {
        await marcos.AdicionarAsync(MarcoDaEsteira.Presenca(boot, quando), cancellationToken);
        await unidade.SalvarAlteracoesAsync(cancellationToken);
    }

    public async Task EncerrarAsync(Guid boot, DateTimeOffset quando, CancellationToken cancellationToken = default)
    {
        await marcos.AdicionarAsync(MarcoDaEsteira.Fim(boot, quando), cancellationToken);
        await unidade.SalvarAlteracoesAsync(cancellationToken);
    }

    public async Task<bool> RegistrarSelecaoAsync(string alias, Guid? idAutorizacao, IReadOnlyList<CausaDaSelecao> causas,
        DateTimeOffset quando, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(causas);
        if (causas.Count == 0) causas = [CausaDaSelecao.Sem(MotivoDaOciosidade.Nenhum)];
        var novos = causas.Select(c => MarcoDaEsteira.Selecao(alias, idAutorizacao, c.Motivo, c.ComTrabalho, c.Provedores, quando)).ToArray();
        // Uma causa por grupo de provedores: duas para os mesmos provedores tornariam o relatório ambíguo.
        if (novos.Select(m => m.Provedores).Distinct().Count() != novos.Length || (novos.Length > 1 && novos.Any(m => m.Provedores is null)))
            throw new ArgumentException("Cada causa da seleção vale para provedores distintos.", nameof(causas));
        // Comparada com a que valia no instante em que foi vista: a mudança gravada depois (falha na volta anterior) entra no seu lugar.
        var ultimas = await marcos.UltimaSelecaoAsync(alias, quando, cancellationToken);
        if (Chaves(ultimas).SetEquals(Chaves(novos))) return false;
        foreach (var novo in novos) await marcos.AdicionarAsync(novo, cancellationToken);
        try
        {
            await unidade.SalvarAlteracoesAsync(cancellationToken);
        }
        catch
        {
            // Não gravada, não conta: a próxima tentativa, no mesmo escopo ou em outro, compara de novo com o banco.
            foreach (var novo in novos) marcos.Descartar(novo);
            throw;
        }
        return true;

        static HashSet<(MotivoDaOciosidade?, bool?, int?)> Chaves(IEnumerable<MarcoDaEsteira> conjunto) =>
            conjunto.Select(m => (m.Motivo, m.ComTrabalho, m.Provedores)).ToHashSet();
    }

    public async Task<bool> RegistrarEsperaAsync(IssueDaEsteira issue, MotivoDaOciosidade motivo, IReadOnlyCollection<AgentKind> provedores,
        DateTimeOffset quando, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(issue);
        ArgumentNullException.ThrowIfNull(provedores);
        var novo = MarcoDaEsteira.EsperaDosProvedores(issue, motivo, provedores, quando);
        // A Issue fora do andamento naquele instante não espera vaga; a espera de antes de ela sair e voltar não vale depois.
        var transicao = await marcos.UltimoAsync(TipoDeMarcoDaEsteira.IssueTransitou, null, issue.Id, novo.Quando, cancellationToken);
        if (transicao is not null && transicao.Para != EstadoDaIssueDaEsteira.EmAndamento) return false;
        var ultimo = await marcos.UltimoAsync(TipoDeMarcoDaEsteira.EsperaDaIssue, null, issue.Id, novo.Quando, cancellationToken);
        if (ultimo is not null && !RelatorioDaEsteira.EsperaValeNoAndamento(ultimo, transicao)) ultimo = null;
        if (ultimo is null || ultimo.Motivo == MotivoDaOciosidade.Nenhum
                ? motivo == MotivoDaOciosidade.Nenhum
                : ultimo.Motivo == motivo && ultimo.Provedores == novo.Provedores && ultimo.ComTrabalho == novo.ComTrabalho)
            return false;
        await marcos.AdicionarAsync(novo, cancellationToken);
        try
        {
            await unidade.SalvarAlteracoesAsync(cancellationToken);
        }
        catch
        {
            // Não gravada, não conta: quem a viu a guarda e tenta de novo, com o mesmo instante.
            marcos.Descartar(novo);
            throw;
        }
        return true;
    }

    public async Task<IReadOnlyList<string>> ProjetosEmOperacaoAsync(CancellationToken cancellationToken = default) =>
        (await marcos.UltimasSelecoesAsync(cancellationToken)).Where(m => m.Motivo != MotivoDaOciosidade.SemAutorizacao)
        .Select(m => m.Alias!).Distinct(StringComparer.Ordinal).ToArray();

    public async Task EncerrarSelecoesAsync(IReadOnlyCollection<string> emVigor, DateTimeOffset quando, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(emVigor);
        var mudou = false;
        foreach (var ultimo in await marcos.UltimasSelecoesAsync(cancellationToken))
        {
            if (ultimo.Motivo == MotivoDaOciosidade.SemAutorizacao || emVigor.Contains(ultimo.Alias!)) continue;
            await marcos.AdicionarAsync(MarcoDaEsteira.Selecao(ultimo.Alias!, null, MotivoDaOciosidade.SemAutorizacao, false, null, quando),
                cancellationToken);
            mudou = true;
        }
        if (mudou) await unidade.SalvarAlteracoesAsync(cancellationToken);
    }

    public async Task<bool> RegistrarCiVerdeAsync(IssueDaEsteira issue, int pullRequest, string head, DateTimeOffset quando,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(issue);
        var marco = MarcoDaEsteira.CiVerde(issue, pullRequest, head, quando);
        if (await marcos.ExisteCiVerdeAsync(issue.Alias, pullRequest, marco.Head!, cancellationToken)) return false;
        await marcos.AdicionarAsync(marco, cancellationToken);
        try
        {
            await unidade.SalvarAlteracoesAsync(cancellationToken);
        }
        catch
        {
            // A leitura do CI segue para as outras PRs no mesmo escopo; esta é tentada de novo na próxima leitura.
            marcos.Descartar(marco);
            throw;
        }
        return true;
    }
}
