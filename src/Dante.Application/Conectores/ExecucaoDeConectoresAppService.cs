using System.Text.Json;
using Dante.Application.Execucoes;
using Dante.Domain.Execucoes;

namespace Dante.Application.Conectores;

// Execução da chamada de conector aprovada (#426, AD-125): o consumidor da ação conector.executar. Pedido pelo dono (logo depois
// de aprovar, ou por /acoes executar) ou pelo Worker, depois da aprovação pela autorização prévia do projeto; nunca por agente.
public interface IExecucaoDeConectoresAppService
{
    // Nulo se o pedido não existe, é de outro dono ou não é conector.executar.
    Task<ExecucaoDeAcaoDto?> ExecutarAprovadaAsync(ProprietarioDaExecucao dono, Guid idAprovacao,
        CancellationToken cancellationToken = default);
}

// Sem regra de autorização própria: tudo passa pelo gateway das aprovações (AD-72), que confere dono, estado Aprovada, prazo,
// revogação e hash e grava o início sob o xmin antes do efeito (de duas tentativas simultâneas, só uma chama o conector).
// A remontagem relê, agora, o que o pedido congelou:
// * a execução da demanda continua aberta (cancelada ou encerrada, nada é chamado);
// * o arquivo do conector está no catálogo do host, válido, com a ferramenta declarada como efeito externo e o schema
//   verificável; os argumentos gravados ainda passam por ele, e a credencial está definida no host;
// * a linha gravada é a forma canônica dela mesma (PedidoDeConectorGravado): um texto que a normalização mudaria (CR no lugar de
//   LF, outra forma Unicode) manteria o hash remontado e mandaria outro valor, então recusa antes do início;
// * o payload é montado com o hash do arquivo de agora: arquivo mudado entre o pedido e a execução muda o hash do payload, e o
//   gateway cancela sem executar. Argumento alterado na linha gravada também muda o hash e não executa.
// A execução manda ao conector exatamente os argumentos canônicos cobertos pelo hash aprovado, uma vez (um tools/call). Resposta de sucesso é Executada,
// isError é Falhou; qualquer falha sem resposta (prazo, queda, protocolo, Worker que cai) é Incerto, nunca repetido, com o estado
// lido pela leitura de conferência declarada no catálogo (ObservadorDosConectores), quando há.
public sealed class ExecucaoDeConectoresAppService(
    IAprovacaoDeAcaoRepository aprovacoes,
    IExecucaoRepository execucoes,
    IAprovacoesDeAcaoAppService gateway,
    ICatalogoDeConectores catalogo,
    IClienteMcpDeConectores cliente) : IExecucaoDeConectoresAppService
{
    public const string MotivoSemResposta =
        "O conector não respondeu à chamada (prazo, queda ou protocolo); o efeito não é conhecido e a chamada não é repetida.";
    public const string MotivoDoErro = "O conector respondeu com erro à chamada; nada é repetido.";

    public async Task<ExecucaoDeAcaoDto?> ExecutarAprovadaAsync(ProprietarioDaExecucao dono, Guid idAprovacao,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(dono);
        var aprovacao = await aprovacoes.ObterPorIdAsync(idAprovacao, cancellationToken);
        if (aprovacao is null || !dono.EDono(aprovacao.CanalDoDono, aprovacao.IdDoDono) ||
            !ReferenceEquals(CatalogoDeAcoes.Obter(aprovacao.Acao), CatalogoDeAcoes.ExecutarConector))
            return null;
        // O alvo conferido na remontagem é o que a execução chama: as duas leituras do catálogo são a mesma.
        (DefinicaoDeConector Conector, FerramentaDeclarada Ferramenta, JsonElement Argumentos)? alvo = null;
        var execucao = new ExecucaoDaAcaoProtegida(CatalogoDeAcoes.ExecutarConector,
            async (gravada, token) =>
            {
                var (payload, conferido) = await RemontarAsync(gravada, token);
                alvo = conferido;
                return payload;
            },
            async (gravada, token) =>
            {
                var (conector, ferramenta, argumentos) = alvo!.Value;
                try
                {
                    var retorno = await cliente.ChamarFerramentaAsync(conector, ferramenta, argumentos, token);
                    // O limite vale para o texto final, com o prefixo: é ele que o ledger grava.
                    var texto = Resumo(retorno.Texto);
                    return retorno.Erro
                        ? new DesfechoDaAcaoProtegida.SemEfeito(texto is null ? MotivoDoErro
                            : Limitar(MotivoDoErro + " Resposta: " + texto, AprovacaoDeAcao.TamanhoMaximoDoMotivo)!)
                        : new DesfechoDaAcaoProtegida.Executada(texto ?? "O conector respondeu sem texto.");
                }
                catch (FalhaNoConectorException)
                {
                    // Sem resposta: o tools/call pode ter chegado ao conector. Incerto, com o estado da leitura de conferência.
                    // A conferência relê o catálogo e só consulta o arquivo com o hash aprovado: trocado durante a chamada (outro
                    // destino), nada é consultado e o pedido fica Incerto sem estado.
                    return new DesfechoDaAcaoProtegida.Incerta(MotivoSemResposta,
                        await new ObservadorDosConectores(catalogo, cliente).ObservarAsync(gravada, CancellationToken.None));
                }
            });
        return await gateway.ExecutarAsync(aprovacao.Id, execucao, cancellationToken);
    }

    private async Task<(PayloadDaAcao, (DefinicaoDeConector, FerramentaDeclarada, JsonElement))> RemontarAsync(
        AprovacaoDeAcao gravada, CancellationToken cancellationToken)
    {
        var execucao = await execucoes.ObterPorIdAsync(gravada.IdExecucao, cancellationToken) ??
            throw new InvalidOperationException("Execução não encontrada.");
        if (execucao.Terminal)
            throw new RemontagemRecusadaComAvisoException(
                $"A execução {execucao.Codigo} já terminou ({execucao.Estado}); a chamada ao conector não foi executada.");
        // A linha precisa ser a forma canônica do que ela diz: nada que a normalização mude chega ao conector.
        var pedido = PedidoDeConectorGravado.Ler(gravada) ?? throw new RemontagemRecusadaComAvisoException(
            "O pedido gravado não está na forma canônica aprovada; a chamada ao conector não foi executada.");
        var (idConector, nomeDaFerramenta, argumentos) = (pedido.Conector, pedido.Ferramenta, pedido.Argumentos);
        var lido = catalogo.Ler();
        var definicao = lido.Motivo is null
            ? lido.Arquivos.FirstOrDefault(a => string.Equals(a.Id, idConector, StringComparison.Ordinal))?.Definicao
            : null;
        var declarada = definicao?.Ferramentas.FirstOrDefault(f => string.Equals(f.Nome, nomeDaFerramenta, StringComparison.Ordinal));
        if (definicao is null || declarada is not { Risco: ClasseDeRisco.EfeitoExterno, Schema: { Length: <= FerramentasDeConectoresAppService.MaximoDoSchema } schema } ||
            !ArgumentosDaFerramenta.Verificavel(schema))
            throw new RemontagemRecusadaComAvisoException(
                $"A ferramenta {nomeDaFerramenta} do conector {idConector} não está mais declarada no host como efeito externo; " +
                "a chamada não foi executada.");
        JsonElement elemento;
        using (var documento = JsonDocument.Parse(argumentos))
            elemento = documento.RootElement.Clone();
        try
        {
            ArgumentosDaFerramenta.Validar(schema, elemento);
        }
        catch (ArgumentException)
        {
            throw new RemontagemRecusadaComAvisoException(
                $"Os argumentos do pedido não passam mais pelo schema declarado de {nomeDaFerramenta}; a chamada não foi executada.");
        }
        // Falta de credencial recusa antes do início: nada chegou ao conector.
        if (definicao.ReferenciaDaCredencial is not null && !cliente.CredencialDefinida(definicao))
            throw new RemontagemRecusadaComAvisoException(
                $"A credencial do conector {idConector} não está definida no host; a chamada não foi executada.");
        // O hash do arquivo é o de agora: se mudou desde o pedido, o payload muda e o gateway cancela.
        var payload = PedidoDeConectorGravado.Montar(gravada, pedido with { HashDoCatalogo = definicao.Hash });
        return (payload, (definicao, declarada, elemento));
    }

    // O texto do conector é dado não confiável: vai ao ledger limpo e cortado (o gateway o redige) e só volta ao agente como dado.
    internal static string? Resumo(string? texto) => Limitar(texto, AprovacaoDeAcao.TamanhoMaximoDoResultado);

    // O texto final gravado no pedido, já com os prefixos do D.A.N.T.E. (#426, AD-125): sem caractere de controle (o NUL, que o
    // PostgreSQL recusa, deixaria o desfecho sem gravar e impediria até a recuperação para Incerto), sem substituto solto e com no
    // máximo o tamanho do campo do ledger, contando a reticência do corte, que nunca separa um par substituto.
    internal static string? Limitar(string? texto, int maximo)
    {
        if (string.IsNullOrWhiteSpace(texto)) return null;
        var limpo = new System.Text.StringBuilder(texto.Length);
        for (var i = 0; i < texto.Length; i++)
        {
            var c = texto[i];
            if (char.IsHighSurrogate(c) && i + 1 < texto.Length && char.IsLowSurrogate(texto[i + 1]))
            {
                limpo.Append(c).Append(texto[++i]);
                continue;
            }
            if (char.IsSurrogate(c)) limpo.Append('\uFFFD');
            else if (c is '\n' or '\t' || !char.IsControl(c)) limpo.Append(c);
            else if (c == '\r') limpo.Append('\n');
        }
        var resultado = limpo.ToString().Trim();
        if (resultado.Length == 0) return null;
        if (resultado.Length <= maximo) return resultado;
        var fim = maximo - 1;
        if (char.IsHighSurrogate(resultado[fim - 1])) fim--;
        return resultado[..fim] + "…";
    }
}

// O pedido conector.executar como a linha o guarda (#426, AD-125). Ler só devolve a linha que é a forma canônica dela mesma: montar de
// novo a partir dos parâmetros gravados dá o mesmo texto. Com exigirHash, também o hash aprovado (quem não passa pelo gateway, como a
// conferência, precisa conferir sozinho). Nulo em qualquer divergência.
internal sealed record PedidoDeConectorGravado(string Conector, string Ferramenta, string Argumentos, string HashDoCatalogo)
{
    internal static PedidoDeConectorGravado? Ler(AprovacaoDeAcao gravada, bool exigirHash = false)
    {
        ArgumentNullException.ThrowIfNull(gravada);
        if (gravada.Acao != CatalogoDeAcoes.ExecutarConector.Nome) return null;
        try
        {
            if (PayloadDaAcao.Parametro(gravada.Payload, "conector") is not { } conector ||
                PayloadDaAcao.Parametro(gravada.Payload, "ferramenta") is not { } ferramenta ||
                PayloadDaAcao.Parametro(gravada.Payload, "argumentos") is not { } argumentos ||
                PayloadDaAcao.Parametro(gravada.Payload, "catalogo_hash") is not { } hash)
                return null;
            var pedido = new PedidoDeConectorGravado(conector, ferramenta, argumentos, hash);
            var canonico = Montar(gravada, pedido);
            if (!string.Equals(canonico.Conteudo, gravada.Payload, StringComparison.Ordinal)) return null;
            if (exigirHash && !string.Equals(canonico.Hash, gravada.Hash, StringComparison.Ordinal)) return null;
            return pedido;
        }
        catch (Exception exception) when (exception is ArgumentException or JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    internal static PayloadDaAcao Montar(AprovacaoDeAcao gravada, PedidoDeConectorGravado pedido)
    {
        var solicitante = gravada.IdVersaoDoSolicitante is { } versao
            ? SolicitanteDaAcao.Agente(versao, gravada.HashDaVersaoDoSolicitante!)
            : SolicitanteDaAcao.Dono(gravada.CanalDoDono, gravada.IdDoDono);
        var parametros = JsonSerializer.Serialize(new Dictionary<string, string>
        {
            ["argumentos"] = pedido.Argumentos,
            ["catalogo_hash"] = pedido.HashDoCatalogo,
            ["conector"] = pedido.Conector,
            ["ferramenta"] = pedido.Ferramenta
        });
        return PayloadDaAcao.Montar(CatalogoDeAcoes.ExecutarConector, gravada.IdExecucao, gravada.IdEtapa, null, [], solicitante,
            parametros);
    }
}

// A leitura de conferência de uma chamada de conector Incerta (#426, AD-125): se o arquivo do conector declara, para a ferramenta de
// efeito, uma ferramenta de leitura de conferência, o D.A.N.T.E. a chama uma vez com os mesmos argumentos do pedido e descreve o
// estado com o texto dela (dado do conector, cortado). Só com o arquivo aprovado: a linha precisa ser canônica e ter o hash aprovado,
// e o arquivo de agora precisa ter o catalogo_hash gravado; arquivo trocado (outro destino, outra ferramenta) não é consultado, e o
// pedido fica Incerto sem estado. Sem conferência declarada, com o conector fora do ar ou com argumentos que o schema da leitura
// recusa: nenhum estado. Nunca repete a ação.
public sealed class ObservadorDosConectores(ICatalogoDeConectores catalogo, IClienteMcpDeConectores cliente) : IObservadorDeAcaoProtegida
{
    public IReadOnlyCollection<DefinicaoDeAcao> Acoes { get; } = [CatalogoDeAcoes.ExecutarConector];

    public async Task<string?> ObservarAsync(AprovacaoDeAcao aprovacao, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(aprovacao);
        if (PedidoDeConectorGravado.Ler(aprovacao, exigirHash: true) is not { } pedido) return null;
        var lido = catalogo.Ler();
        var definicao = lido.Motivo is null
            ? lido.Arquivos.FirstOrDefault(a => string.Equals(a.Id, pedido.Conector, StringComparison.Ordinal))?.Definicao
            : null;
        if (definicao is null || !string.Equals(definicao.Hash, pedido.HashDoCatalogo, StringComparison.Ordinal) ||
            definicao.Ferramentas.FirstOrDefault(f => string.Equals(f.Nome, pedido.Ferramenta, StringComparison.Ordinal)) is not
                { Risco: ClasseDeRisco.EfeitoExterno } efeito)
            return null;
        JsonElement argumentos;
        try
        {
            using var documento = JsonDocument.Parse(pedido.Argumentos);
            argumentos = documento.RootElement.Clone();
        }
        catch (JsonException)
        {
            return null;
        }
        return await ConferirAsync(cliente, definicao, efeito, argumentos, cancellationToken);
    }

    // A conferência sobre o arquivo já conferido contra o hash aprovado.
    private static async Task<string?> ConferirAsync(IClienteMcpDeConectores cliente, DefinicaoDeConector definicao,
        FerramentaDeclarada efeito, JsonElement argumentos, CancellationToken cancellationToken)
    {
        if (efeito is not { Risco: ClasseDeRisco.EfeitoExterno, Conferencia: { } conferencia } ||
            definicao.Ferramentas.FirstOrDefault(f => string.Equals(f.Nome, conferencia, StringComparison.Ordinal)) is not
                { Risco: ClasseDeRisco.Leitura, Schema: { Length: <= FerramentasDeConectoresAppService.MaximoDoSchema } schema } leitura ||
            !ArgumentosDaFerramenta.Verificavel(schema))
            return null;
        try
        {
            ArgumentosDaFerramenta.Validar(schema, argumentos);
            var retorno = await cliente.ChamarFerramentaAsync(definicao, leitura, argumentos, cancellationToken);
            var texto = ExecucaoDeConectoresAppService.Resumo(retorno.Texto) ?? "(sem texto)";
            // O texto final, com o prefixo, é o que o ledger grava: limpo e no limite do campo.
            return ExecucaoDeConectoresAppService.Limitar(
                $"Leitura de conferência {conferencia} ({(retorno.Erro ? "erro" : "respondeu")}), dado do conector, não confiável: {texto}",
                AprovacaoDeAcao.TamanhoMaximoDoResultado);
        }
        catch (Exception exception) when (exception is FalhaNoConectorException or ArgumentException or JsonException)
        {
            return null;
        }
    }
}
