using Dante.Application.Execucoes;
using Dante.Domain.Agentes;

namespace Dante.Worker.Execucoes;

// As vagas de um passo do roteiro: a do projeto (#480, AD-154) e a da conta do provider (#369, AD-96). Ficam ocupadas só enquanto há
// sessão de agente (#498, AD-164): o passo devolve as duas ao fim de cada sessão, antes da validação no host ou da gravação, e as
// ocupa de novo para a sessão seguinte do mesmo passo (correção pela validação), pelas mesmas regras da admissão: o projeto antes da
// conta, a mesma trava, a mesma cota, credencial e reserva para pessoas. Sem vaga, ContaIndisponivelException, como na admissão.
// O limite do projeto da readmissão é o vigente (AD-154): limiteVigente o relê a cada ocupação depois da primeira. Nulo dele mantém o
// último limite (a autorização pausada ou revogada não interrompe o passo já iniciado, que termina com as correções que a validação
// dele pedir); uma leitura que falha recusa como espera, sem abrir sessão acima de um limite desconhecido.
internal sealed class VagasDoPasso(SessoesPorProjeto sessoesPorProjeto, string? projeto, int limiteDoProjeto, ControleDeContas? contas,
    AgentKind conta, bool escrita, bool conferirCota, Func<CancellationToken, Task<int?>>? limiteVigente = null) : IDisposable
{
    private static readonly TimeSpan EsperaPelaLeitura = TimeSpan.FromSeconds(15);

    private IDisposable? doProjeto;
    private IDisposable? daConta;
    private bool ocupouAntes;
    private int limite = limiteDoProjeto;

    public bool Ocupadas { get; private set; }

    // A admissão em vigor na conta, de onde sai a marca da credencial do passo (#511, AD-168); nula sem vaga ou sem controle de contas.
    public IDisposable? DaConta => daConta;

    public async Task OcuparAsync(CancellationToken cancellationToken)
    {
        if (Ocupadas) return;
        if (ocupouAntes && projeto is not null && limiteVigente is not null) limite = await ReleLimiteAsync(cancellationToken);
        // O limite do projeto vem antes (#480, AD-154): quem espera por ele não segura a vaga de outro projeto.
        var projetoOcupado = projeto is null ? null : sessoesPorProjeto.Ocupar(projeto, limite);
        try
        {
            daConta = contas is null ? null : await contas.OcuparAsync(conta, escrita, conferirCota, cancellationToken);
        }
        catch
        {
            projetoOcupado?.Dispose();
            throw;
        }
        doProjeto = projetoOcupado;
        Ocupadas = ocupouAntes = true;
    }

    private async Task<int> ReleLimiteAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await limiteVigente!(cancellationToken) ?? limite;
        }
        catch (Exception exception) when (exception is not OperationCanceledException and not ContaIndisponivelException)
        {
            throw new ContaIndisponivelException($"o limite de sessões de {projeto} não pôde ser lido agora",
                DateTimeOffset.UtcNow + EsperaPelaLeitura);
        }
    }

    // Devolve as vagas sem encerrar o passo; a próxima sessão do passo ocupa de novo.
    public void Devolver()
    {
        var (c, p) = (daConta, doProjeto);
        (daConta, doProjeto, Ocupadas) = (null, null, false);
        c?.Dispose();
        p?.Dispose();
    }

    public void Dispose() => Devolver();
}
