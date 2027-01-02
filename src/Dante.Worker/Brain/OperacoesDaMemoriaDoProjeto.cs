using System.Text.Json;
using Dante.Application.BuscaDoBrain;
using Dante.Application.CapturaDeConhecimento;
using Dante.Application.Conhecimentos;
using Dante.Application.SegurancaDoBrain;
using Dante.Domain.CapturaDeConhecimento;
using Dante.Domain.Conhecimentos;
using static Dante.Worker.Brain.OperacoesMcpDoBrain;

namespace Dante.Worker.Brain;

// Memória do projeto (#421, AD-123): o dante_brain de uma sessão aberta pelo orquestrador, sem mensagem do Telegram. O escopo
// (dono da raiz, espaço/projeto do Brain do projeto operacional, concessão da versão) foi fixado na abertura e nunca vem dos
// argumentos. Leitura: escopo, busca e candidatos pendentes. LeituraECaptura: também cria e corrige candidato pendente, sempre
// ConclusaoDoAgente, com agente, equipe e demanda na proveniência. Confirmar, descartar, atualizar, relacionar, registrar fonte
// e trocar de projeto não existem aqui: são atos do dono, pelo Telegram. Cada operação reabre o escopo e confere o acesso de
// novo (espaço/projeto arquivado ou removido encerra o canal); a troca do vínculo do projeto vale para as sessões novas.
public sealed class OperacoesDaMemoriaDoProjeto(IServiceScopeFactory scopes)
{
    public async Task<object?> ExecutarAsync(MemoriaDaSessaoDto memoria, string instancia, string sessao, string nome,
        JsonElement args, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(memoria);
        // Fora da concessão, antes de qualquer escopo ou banco: o mesmo erro da ferramenta inexistente.
        ServidorMcpDoBrain.Validar(nome, args, ServidorMcpDoBrain.FerramentasDaMemoria(memoria.Concessao));
        await using var scope = scopes.CreateAsyncScope(); var servicos = scope.ServiceProvider; var acesso = memoria.Acesso;
        servicos.GetRequiredService<AutorizacaoDoBrain>().Estabelecer(memoria.Identidade, acesso);
        try { await servicos.GetRequiredService<LeituraDoBrainAppService>().ValidarAcessoAsync(acesso, ct); }
        catch (UnauthorizedAccessException) { throw ErroDoBrainMcp.EscopoMudou(); }
        var captura = servicos.GetRequiredService<ICapturaDeConhecimentoAppService>();
        switch (nome)
        {
            case "brain_obter_escopo":
                return new { espaco = memoria.Espaco, projeto = memoria.Projeto, sessao, memoria = memoria.Concessao.ToString(),
                    projetoOperacional = memoria.Origem.ProjetoOperacional, agente = memoria.Origem.Agente,
                    equipe = memoria.Origem.Equipe, demanda = memoria.Origem.Demanda };
            case "brain_buscar_conhecimento":
                return await servicos.GetRequiredService<BuscaDoBrainAppService>().BuscarAsync(acesso, new()
                { Texto = Texto(args, "texto", 2000), Limite = Limite(args), Deslocamento = Deslocamento(args), Tipo = OpcionalEnum<TipoDeConhecimento>(args, "tipo"),
                    NaturezaDeOrigem = OpcionalEnum<NaturezaDoConteudo>(args, "natureza"), Tags = Lista(args, "tags") }, ct);
            case "brain_listar_candidatos":
                var candidatos = await captura.ListarPendentesAsync(acesso.IdEspacoDeConhecimento, acesso.IdProjeto, Limite(args), ct, Deslocamento(args),
                    Lista(args, "tags"), args.TryGetProperty("texto", out _) ? Texto(args, "texto", 2000) : null);
                return new { candidatos = candidatos.Where(x => Permitida(x.Sensibilidade)).Select(Resumir).ToArray(), limite = Limite(args), deslocamento = Deslocamento(args) };
            case "brain_capturar_conhecimento":
                return RespostaDaCaptura(await captura.CapturarAsync(Candidato(memoria, instancia, sessao, args), ct));
            case "brain_corrigir_candidato":
                CandidatoDeConhecimentoDto anterior;
                // Inexistente, de outro projeto ou acima da sensibilidade permitida: a mesma recusa, sem oráculo.
                try { anterior = await captura.ObterCandidatoAsync(acesso.IdEspacoDeConhecimento, acesso.IdProjeto, Id(args, "id"), ct); }
                catch (ArgumentException) { throw ErroDoBrainMcp.NaoEncontrado(); }
                if (!Permitida(anterior.Sensibilidade)) throw ErroDoBrainMcp.NaoEncontrado();
                if (anterior.Estado != EstadoDoCandidato.Pendente || anterior.Revisao != Inteiro(args, "revisao")) throw ErroDoBrainMcp.Revisao();
                var correcao = Candidato(memoria, instancia, sessao, args) with
                {
                    Titulo = args.TryGetProperty("titulo", out _) ? Texto(args, "titulo", 300) : anterior.Titulo,
                    Tags = args.TryGetProperty("tags", out _) ? Lista(args, "tags") : anterior.Tags ?? [],
                    Tipo = OpcionalEnum<TipoDeConhecimento>(args, "tipo") ?? anterior.Tipo,
                    Sensibilidade = OpcionalEnum<Sensibilidade>(args, "sensibilidade") ?? anterior.Sensibilidade
                };
                if (correcao.Natureza != anterior.Natureza) throw ErroDoBrainMcp.Entrada(ErrosDoBrainMcp.DetalheNatureza);
                return new { candidato = Resumir(await captura.CorrigirAsync(acesso.IdEspacoDeConhecimento, acesso.IdProjeto, anterior.Id, anterior.Revisao, correcao, ct)),
                    confirmado = false, instrucao = InstrucaoDoCandidato };
            default: throw ErroDoBrainMcp.Entrada();
        }
    }

    // A deduplicação é a do caso de uso (CapturarAsync), sem mudança: o equivalente pendente recebe esta origem; o equivalente
    // já encerrado (promovido, rejeitado ou descartado) volta como está, sem nova origem. A resposta diz o que de fato aconteceu:
    // novo pendente, origem acrescentada a um pendente existente ou nenhum registro, com o estado real do equivalente.
    internal enum DesfechoDaCaptura { CandidatoCriado, OrigemAcrescentada, EquivalenteEncerrado }

    internal static DesfechoDaCaptura Desfecho(CandidatoDeConhecimentoDto salvo) => salvo.Estado != EstadoDoCandidato.Pendente
        ? DesfechoDaCaptura.EquivalenteEncerrado
        // Revisão 1 é o candidato recém-criado; o pendente equivalente só volta depois de registrar esta origem (revisão > 1).
        : salvo.Revisao > 1 ? DesfechoDaCaptura.OrigemAcrescentada : DesfechoDaCaptura.CandidatoCriado;

    internal static object RespostaDaCaptura(CandidatoDeConhecimentoDto salvo)
    {
        var desfecho = Desfecho(salvo);
        if (desfecho == DesfechoDaCaptura.EquivalenteEncerrado)
            return new
            {
                desfecho = desfecho.ToString(), candidatoCriado = false, origemRegistrada = false, possivelDuplicidade = true, confirmado = false,
                // Acima da sensibilidade da memória, só o estado: o conteúdo do equivalente não sai desta sessão.
                equivalente = Permitida(salvo.Sensibilidade) ? Resumir(salvo) : new { salvo.Id, estado = salvo.Estado.ToString() },
                estado = salvo.Estado.ToString(),
                instrucao = InstrucaoDoEquivalenteEncerrado(salvo.Estado)
            };
        return new
        {
            desfecho = desfecho.ToString(), candidatoCriado = desfecho == DesfechoDaCaptura.CandidatoCriado, origemRegistrada = true,
            possivelDuplicidade = desfecho == DesfechoDaCaptura.OrigemAcrescentada, confirmado = false, candidato = Resumir(salvo),
            estado = salvo.Estado.ToString(),
            instrucao = desfecho == DesfechoDaCaptura.CandidatoCriado ? InstrucaoDoCandidato : InstrucaoDaOrigemAcrescentada
        };
    }

    internal const string InstrucaoDaOrigemAcrescentada = "Já existia candidato pendente equivalente neste projeto: esta captura foi " +
        "acrescentada a ele como nova origem, e nenhum candidato novo foi criado. Ele continua conclusão do agente, não confirmada. " +
        "Nada foi consolidado: confirmar ou descartar é ato do dono, fora desta sessão.";

    internal static string InstrucaoDoEquivalenteEncerrado(EstadoDoCandidato estado) => estado switch
    {
        EstadoDoCandidato.Promovido => "Já existe candidato equivalente neste projeto, já consolidado pelo dono (Promovido). ",
        EstadoDoCandidato.Rejeitado => "Já existe candidato equivalente neste projeto, rejeitado pelo dono (Rejeitado). ",
        _ => "Já existe candidato equivalente neste projeto, descartado (Descartado). "
    } + "Nenhum candidato pendente foi criado e esta captura não foi registrada como nova origem. Não repita a captura; " +
        "se o conteúdo mudou, capture o que for diferente.";

    internal const string InstrucaoDoCandidato = "Candidato pendente, conclusão do agente, não confirmada. Nada foi consolidado: " +
        "confirmar ou descartar é ato do dono, fora desta sessão.";

    // Sem mensagem do usuário não há declaração literal dele: só conclusão do agente, sem fundamento em fonte.
    internal static CapturaDeConhecimentoDto Candidato(MemoriaDaSessaoDto memoria, string instancia, string sessao, JsonElement args)
    {
        if (args.TryGetProperty("fundamento", out _)) throw ErroDoBrainMcp.Entrada(ErrosDoBrainMcp.DetalheFundamentoNaMemoria);
        var dto = Captura(args, memoria.Acesso, Proveniencia(memoria, instancia, sessao));
        return dto.Natureza == NaturezaDoConteudo.ConclusaoDoAgente ? dto : throw ErroDoBrainMcp.Entrada(ErrosDoBrainMcp.DetalheSemMensagemDoUsuario);
    }

    // Agente (handle e versão), equipe e demanda, fixados pelo orquestrador; a sessão leva a instância do processo (#249).
    internal static ProvenienciaDto Proveniencia(MemoriaDaSessaoDto memoria, string instancia, string sessao)
    {
        var origem = memoria.Origem;
        return new()
        {
            IdResponsavel = memoria.Identidade.IdUsuario,
            Origem = $"MCP/agente:{origem.Agente}@v{origem.VersaoDoAgente};equipe:{origem.Equipe ?? "-"};demanda:{origem.Demanda ?? "-"};" +
                     $"sessao:{instancia}:{sessao}",
            ReferenciaDaFonte = $"projeto-operacional:{origem.ProjetoOperacional}" + (origem.Demanda is { } demanda ? $";demanda:{demanda}" : ""),
            TrechoDaFonte = "Conteúdo selecionado pelo agente na sessão da memória do projeto."
        };
    }
}
