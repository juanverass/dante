namespace Dante.Application.Conectores;

// Estado dos conectores MCP externos (#404, AD-117):
// 1. o catálogo vem do host a cada consulta; arquivo inválido desabilita só aquele conector, com o motivo;
// 2. conector válido sem a credencial definida no host fica indisponível sem ser contatado;
// 3. os demais conversam um de cada vez, cada um no próprio prazo; a falha de um (prazo, tamanho, queda, protocolo,
//    contenção ausente) vira o motivo dele e não interrompe a consulta;
// 4. as ferramentas anunciadas são conferidas contra as declaradas (ConferenciaDeFerramentas); das não declaradas só
//    a contagem chega ao estado, nunca o nome que o servidor escolheu.
public sealed class ConectoresAppService(ICatalogoDeConectores catalogo, IClienteMcpDeConectores cliente) : IConectoresAppService
{
    public async Task<EstadoDosConectoresDto> ConsultarAsync(CancellationToken cancellationToken = default)
    {
        var lido = catalogo.Ler();
        if (lido.Motivo is not null) return new([], lido.Motivo);
        var estados = new List<EstadoDoConectorDto>();
        foreach (var arquivo in lido.Arquivos.OrderBy(a => a.Id, StringComparer.Ordinal))
            estados.Add(await ConsultarAsync(arquivo, cancellationToken));
        return new(estados);
    }

    private async Task<EstadoDoConectorDto> ConsultarAsync(ArquivoDeConector arquivo, CancellationToken cancellationToken)
    {
        if (arquivo.Definicao is not { } definicao)
            return new()
            {
                Id = arquivo.Id, Situacao = SituacaoDoConector.Desabilitado, HashDoArquivo = arquivo.Hash,
                Motivo = arquivo.Motivo ?? "Arquivo do conector inválido."
            };

        var credencialDefinida = definicao.ReferenciaDaCredencial is null ? (bool?)null : cliente.CredencialDefinida(definicao);
        var estado = new EstadoDoConectorDto
        {
            Id = definicao.Id, Situacao = SituacaoDoConector.Indisponivel, HashDoArquivo = definicao.Hash,
            Versao = definicao.Versao, Transporte = definicao.Transporte,
            Destino = definicao.Transporte == TransporteDoConector.Stdio ? definicao.Executavel : definicao.Url!.AbsoluteUri,
            ReferenciaDaCredencial = definicao.ReferenciaDaCredencial, CredencialDefinida = credencialDefinida,
            Ferramentas = definicao.Ferramentas
                .Select(f => new FerramentaDoConectorDto(f.Nome, f.Risco, SituacaoDaFerramenta.AusenteNoServidor)).ToArray()
        };
        if (credencialDefinida == false)
            return estado with { Motivo = "A credencial do conector não está definida no host; nada foi contatado." };

        try
        {
            var oferecidas = await cliente.ListarFerramentasAsync(definicao, cancellationToken);
            var conferencia = ConferenciaDeFerramentas.Conferir(definicao.Ferramentas, oferecidas);
            return estado with
            {
                Situacao = SituacaoDoConector.Disponivel, Ferramentas = conferencia.Declaradas,
                FerramentasNaoDeclaradas = conferencia.NaoDeclaradas
            };
        }
        catch (FalhaNoConectorException falha)
        {
            return estado with { Motivo = falha.Message };
        }
    }
}
