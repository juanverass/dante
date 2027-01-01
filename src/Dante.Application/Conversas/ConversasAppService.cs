using Dante.Application.Agentes;
using Dante.Application.Comum;
using Dante.Application.Demandas;
using Dante.Application.Execucoes;
using Dante.Application.SegurancaDoBrain;
using Dante.Domain.Agentes;
using Dante.Domain.Conversas;
using Dante.Domain.Demandas;

namespace Dante.Application.Conversas;

// Conversas individuais persistentes (#415, AD-122) no módulo conversas (AD-102). Cada operação é uma transação do módulo;
// o agente e o projeto, do ledger, são conferidos por caso de uso e guardados só por Id. A mensagem do dono é gravada uma
// vez por chave (índice único por conversa) e a resposta, uma vez por mensagem do dono (índice único da respondida): reenviar
// com a mesma chave nunca gera segunda resposta. Credencial na mensagem do dono é recusada antes de ler ou gravar qualquer
// coisa; na resposta do agente, vira conteúdo protegido. Nenhum texto daqui vai ao ledger de execuções nem ao Brain.
internal sealed class ConversasAppService(
    IConversaRepository conversas,
    IMensagemDaConversaRepository mensagens,
    IUnitOfWorkDaConversas unidade,
    ICadastroDeAgentesAppService agentes,
    IProjetoOperacionalRepository? projetos = null,
    TimeProvider? relogio = null) : IConversasAppService
{
    private readonly TimeProvider relogio = relogio ?? TimeProvider.System;

    public async Task<ConversaDto> CriarAsync(ProprietarioDaExecucao dono, NovaConversaDto nova,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(dono);
        ArgumentNullException.ThrowIfNull(nova);
        var handle = nova.HandleDoAgente?.Trim() ?? "";
        var resolucao = await agentes.ResolverAsync(handle, cancellationToken);
        if (RegrasDaConversa.RecusaDoAgente(resolucao) is { } recusa) throw new InvalidOperationException(recusa);
        Guid? idProjeto = null;
        if (!string.IsNullOrWhiteSpace(nova.ChaveDoProjeto))
        {
            if (projetos is null) throw new InvalidOperationException("Projetos indisponíveis (banco); nada foi criado.");
            var projeto = await ProjetosOperacionaisAppService.DoDonoAsync(projetos, dono, nova.ChaveDoProjeto, cancellationToken)
                ?? throw new InvalidOperationException($"O projeto {nova.ChaveDoProjeto.Trim()} não existe.");
            if (!projeto.AceitaDemandas) throw new InvalidOperationException($"O projeto {projeto.Chave} está arquivado.");
            if (!projeto.Participa(TipoDeDestinatario.Agente, resolucao.Handle))
                throw new InvalidOperationException($"O agente {resolucao.Handle} não participa do projeto {projeto.Chave}.");
            idProjeto = projeto.Id;
        }
        var conversa = new Conversa(dono.Canal, dono.IdDoUsuario, resolucao.Agente!.Id, resolucao.Handle, idProjeto,
            relogio.GetUtcNow());
        await conversas.AdicionarAsync(conversa, cancellationToken);
        await unidade.SalvarAlteracoesAsync(cancellationToken);
        return Dto(conversa);
    }

    public async Task<IReadOnlyList<ConversaDto>> ListarAsync(ProprietarioDaExecucao dono,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(dono);
        return [.. (await conversas.ListarDoDonoAsync(dono.Identidades, cancellationToken)).Select(Dto)];
    }

    public async Task<ConversaDto?> ObterAsync(ProprietarioDaExecucao dono, Guid id,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(dono);
        var conversa = await conversas.ObterPorIdAsync(id, cancellationToken);
        return conversa is not null && dono.EDono(conversa.CanalDoDono, conversa.IdDoDono) ? Dto(conversa) : null;
    }

    public async Task<IReadOnlyList<MensagemDaConversaDto>> ListarMensagensAsync(ProprietarioDaExecucao dono, Guid id,
        int maximo, CancellationToken cancellationToken = default)
    {
        var conversa = await DoDonoAsync(dono, id, cancellationToken);
        return [.. (await mensagens.ListarRecentesAsync(conversa.Id, Math.Max(1, maximo), cancellationToken)).Select(Dto)];
    }

    public async Task<MensagemRecebidaDto> ReceberAsync(ProprietarioDaExecucao dono, Guid id, string texto, string chave,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(dono);
        // Antes de qualquer leitura: credencial, texto vazio ou longo demais e comando da CLI nunca são gravados nem enviados.
        if (RegrasDaConversa.RecusaDaMensagemDoDono(texto) is { } recusa) throw new ArgumentException(recusa);
        if (!Conversa.ChaveValida(chave))
            throw new ArgumentException("Chave da mensagem inválida: até 128 caracteres entre letras, números e . _ : / # -.");
        // Substituto solto e caractere nulo (que o PostgreSQL não grava) são normalizados; o resultado é inspecionado de novo.
        texto = TextoUnicode.Persistivel(texto);
        if (RegrasDaConversa.RecusaDaMensagemDoDono(texto) is { } recusaDoValido) throw new ArgumentException(recusaDoValido);
        for (var passada = 0; ; passada++)
        {
            var conversa = await DoDonoAsync(dono, id, cancellationToken);
            if (await mensagens.ObterPorChaveAsync(conversa.Id, chave, cancellationToken) is { } existente)
            {
                // A resposta já gravada é só consulta; sem ela, o reenvio pede um turno novo, que obedece às mesmas regras
                // de uma mensagem nova: conversa ativa e texto gravado seguro (o reenvio manda o gravado, não o recebido).
                var resposta = await mensagens.ObterRespostaAsync(existente.Id, cancellationToken);
                if (resposta is null)
                {
                    ExigirAtiva(conversa);
                    if (RegrasDaConversa.RecusaDaMensagemDoDono(existente.Texto) is { } recusaDaGravada)
                        throw new ArgumentException("A mensagem gravada com esta chave não pode ser enviada ao agente: " +
                                                    recusaDaGravada);
                }
                return new MensagemRecebidaDto(Dto(conversa), Dto(existente), Nova: false,
                    resposta is null ? null : Dto(resposta));
            }
            var mensagem = conversa.ReceberDoDono(texto, chave, relogio.GetUtcNow());
            try
            {
                conversas.Atualizar(conversa);
                await mensagens.AdicionarAsync(mensagem, cancellationToken);
                await unidade.SalvarAlteracoesAsync(cancellationToken);
                return new MensagemRecebidaDto(Dto(conversa), Dto(mensagem), Nova: true, Resposta: null);
            }
            catch (ConflitoDeConcorrenciaException) when (passada < 4)
            {
                // Outra mensagem da mesma conversa (ou a mesma chave) venceu: relê e decide de novo.
                mensagens.Descartar(mensagem);
                conversas.Descartar(conversa);
            }
        }
    }

    public async Task<RetomadaDaConversaDto> ObterRetomadaAsync(ProprietarioDaExecucao dono, Guid id,
        Guid idMensagemRespondida, CancellationToken cancellationToken = default)
    {
        var conversa = await DoDonoAsync(dono, id, cancellationToken);
        // A retomada abre uma sessão nova: nunca numa conversa encerrada.
        ExigirAtiva(conversa);
        var anteriores = (await mensagens.ListarRecentesAsync(conversa.Id, RegrasDaConversa.MensagensNoResumo + 1, cancellationToken))
            .Where(mensagem => mensagem.Id != idMensagemRespondida && mensagem.IdRespondida != idMensagemRespondida)
            .TakeLast(RegrasDaConversa.MensagensNoResumo).ToList();
        // Do mais recente para o mais antigo, até o total: o assunto atual tem preferência.
        var resumo = new List<MensagemDaConversaDto>();
        var total = 0;
        for (var i = anteriores.Count - 1; i >= 0; i--)
        {
            // O histórico vai a uma sessão nova: cada mensagem gravada é inspecionada inteira e depois do corte, e o que
            // pareça credencial (gravado antes da regra, por outra porta ou por um caminho futuro) vai só como protegido.
            var texto = RegrasDaConversa.ParaGravarOuProtegido(anteriores[i].Texto, RegrasDaConversa.TamanhoMaximoNoResumo);
            if (total + texto.Length > RegrasDaConversa.TamanhoTotalDoResumo) break;
            total += texto.Length;
            resumo.Insert(0, Dto(anteriores[i]) with { Texto = texto });
        }
        return new RetomadaDaConversaDto(Dto(conversa), conversa.CanalDoDono, conversa.IdDoDono, conversa.IdAgente, resumo);
    }

    public async Task<MensagemDaConversaDto> ResponderAsync(ProprietarioDaExecucao dono, Guid id, Guid idMensagemDoDono,
        string texto, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(texto);
        // O texto integral, o normalizado (sem nulo nem substituto solto, que o PostgreSQL não grava) e o cortado são
        // inspecionados: uma credencial que atravesse o limite ou surja da normalização não escapa pela parte que sobra.
        var gravado = RegrasDaConversa.ParaGravarOuProtegido(texto, MensagemDaConversa.TamanhoMaximoDoTexto);
        if (string.IsNullOrWhiteSpace(gravado)) throw new ArgumentException("A resposta do agente está vazia.");
        for (var passada = 0; ; passada++)
        {
            var conversa = await DoDonoAsync(dono, id, cancellationToken);
            var pergunta = await mensagens.ObterPorIdAsync(idMensagemDoDono, cancellationToken);
            if (pergunta is null || pergunta.IdConversa != conversa.Id || pergunta.Autor != AutorDaMensagem.Dono)
                throw new InvalidOperationException("A mensagem respondida não é desta conversa.");
            if (await mensagens.ObterRespostaAsync(pergunta.Id, cancellationToken) is { } existente) return Dto(existente);
            var resposta = conversa.ResponderCom(pergunta, gravado, relogio.GetUtcNow());
            try
            {
                conversas.Atualizar(conversa);
                await mensagens.AdicionarAsync(resposta, cancellationToken);
                await unidade.SalvarAlteracoesAsync(cancellationToken);
                return Dto(resposta);
            }
            catch (ConflitoDeConcorrenciaException) when (passada < 4)
            {
                mensagens.Descartar(resposta);
                conversas.Descartar(conversa);
            }
        }
    }

    public async Task<ConversaDto> EncerrarAsync(ProprietarioDaExecucao dono, Guid id,
        CancellationToken cancellationToken = default)
    {
        var conversa = await DoDonoAsync(dono, id, cancellationToken);
        conversa.Encerrar(relogio.GetUtcNow());
        conversas.Atualizar(conversa);
        await unidade.SalvarAlteracoesAsync(cancellationToken);
        return Dto(conversa);
    }

    public async Task ExcluirAsync(ProprietarioDaExecucao dono, Guid id, CancellationToken cancellationToken = default)
    {
        var conversa = await DoDonoAsync(dono, id, cancellationToken);
        foreach (var mensagem in await mensagens.ListarParaRemoverAsync(conversa.Id, cancellationToken))
            mensagens.Remover(mensagem);
        conversas.Remover(conversa);
        await unidade.SalvarAlteracoesAsync(cancellationToken);
    }

    // Conversa de outro dono é tratada como inexistente.
    private async Task<Conversa> DoDonoAsync(ProprietarioDaExecucao dono, Guid id, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(dono);
        var conversa = await conversas.ObterPorIdAsync(id, cancellationToken);
        if (conversa is null || !dono.EDono(conversa.CanalDoDono, conversa.IdDoDono))
            throw new InvalidOperationException("A conversa não existe.");
        return conversa;
    }

    private static void ExigirAtiva(Conversa conversa)
    {
        if (conversa.Estado != EstadoDaConversa.Ativa) throw new InvalidOperationException("A conversa está encerrada.");
    }

    private static ConversaDto Dto(Conversa conversa) => new(conversa.Id, conversa.HandleDoAgente, conversa.IdProjeto,
        conversa.Estado, conversa.UltimaSequencia, conversa.CriadaEm, conversa.AtualizadaEm);

    private static MensagemDaConversaDto Dto(MensagemDaConversa mensagem) =>
        new(mensagem.Id, mensagem.Sequencia, mensagem.Autor, mensagem.Texto, mensagem.Instante);
}
