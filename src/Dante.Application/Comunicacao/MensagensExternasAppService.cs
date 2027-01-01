using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dante.Application.Comum;
using Dante.Application.Demandas;
using Dante.Application.Execucoes;
using Dante.Domain.Comunicacao;
using Dante.Domain.Demandas;
using Dante.Domain.Execucoes;

namespace Dante.Application.Comunicacao;

// Caso de uso das mensagens externas (#429, AD-127). O domínio garante a forma dos modelos, dos campos, da supressão e dos limites; o
// gateway da AD-72 garante dono, hash, prazo e execução única (CAS); o banco confere de novo supressão e limites ao reservar. Aqui:
// os fatos do pedido (projeto da demanda, modelo ativo, conteúdo preenchido), a remontagem com os fatos de agora e a ordem da
// execução: reservar, conferir no ledger, enviar uma vez, gravar o desfecho.
internal sealed class MensagensExternasAppService(
    IAprovacoesDeAcaoAppService gateway,
    IAprovacaoDeAcaoRepository aprovacoes,
    IExecucaoRepository execucoes,
    IDemandaRepository demandas,
    IProjetoOperacionalRepository projetos,
    IModeloDeMensagemRepository modelos,
    IVersaoDoModeloDeMensagemRepository versoes,
    ISupressaoDeDestinatarioRepository supressoes,
    ILimiteDeEnvioRepository limites,
    IReservasDeEnvio reservas,
    IUnitOfWorkDaComunicacao unidade,
    IConferenciaDeEnvioAutorizado conferencia,
    IEnumerable<CanalDeMensagens> canais,
    TimeProvider? relogio = null) : IMensagensExternasAppService
{
    private readonly TimeProvider relogio = relogio ?? TimeProvider.System;
    private readonly IReadOnlyList<CanalDeMensagens> canais = canais?.ToArray() ?? [];

    // O que a ação faz, fixo no payload: outro canal é outro alcance e outro hash.
    public static IReadOnlyList<string> Capacidades(string canal) => ["mensagem.canal:" + canal];

    // ---- modelos, limites e supressão ----

    public async Task<CriacaoDeVersaoDoModeloDto> CriarVersaoAsync(ProprietarioDaExecucao dono, string projeto, string modelo,
        string canal, NovaVersaoDeModeloDto conteudo, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(conteudo);
        var doProjeto = await ProjetoDoDonoAsync(dono, projeto, cancellationToken);
        var definicao = DefinicaoDoModeloDeMensagem.Criar(conteudo.Texto, conteudo.Campos, conteudo.Links);
        var agora = relogio.GetUtcNow();
        var existente = await modelos.ObterPorNomeAsync(doProjeto.Id, modelo, cancellationToken);
        if (existente is not null && existente.Canal != canal)
            throw new InvalidOperationException($"O modelo {modelo} é do canal {existente.Canal}; o canal não muda.");
        if (existente is not null && await versoes.ObterPorHashAsync(existente.Id, definicao.Hash(), cancellationToken) is { } igual)
            return new(Dto(existente), Dto(igual), VersaoCriada: false);
        var alvo = existente ?? new ModeloDeMensagem(doProjeto.Id, modelo, canal, dono.IdDoUsuario, agora);
        if (existente is null) await modelos.AdicionarAsync(alvo, cancellationToken);
        var versao = alvo.NovaVersao(definicao, dono.IdDoUsuario, agora);
        await versoes.AdicionarAsync(versao, cancellationToken);
        await unidade.SalvarAlteracoesAsync(cancellationToken);
        return new(Dto(alvo), Dto(versao), VersaoCriada: true);
    }

    public async Task<ModeloDeMensagemDto> AtivarAsync(ProprietarioDaExecucao dono, string projeto, string modelo, int numero,
        string hashConfirmado, CancellationToken cancellationToken = default)
    {
        var doProjeto = await ProjetoDoDonoAsync(dono, projeto, cancellationToken);
        var alvo = await modelos.ObterPorNomeAsync(doProjeto.Id, modelo, cancellationToken) ??
            throw new InvalidOperationException("Modelo não encontrado.");
        var versao = await versoes.ObterPorNumeroAsync(alvo.Id, numero, cancellationToken) ??
            throw new InvalidOperationException("Versão não encontrada.");
        alvo.Ativar(versao, hashConfirmado, dono.IdDoUsuario, relogio.GetUtcNow());
        modelos.Atualizar(alvo);
        await unidade.SalvarAlteracoesAsync(cancellationToken);
        return Dto(alvo);
    }

    public async Task<ModeloDeMensagemDto> DesativarAsync(ProprietarioDaExecucao dono, string projeto, string modelo,
        CancellationToken cancellationToken = default)
    {
        var doProjeto = await ProjetoDoDonoAsync(dono, projeto, cancellationToken);
        var alvo = await modelos.ObterPorNomeAsync(doProjeto.Id, modelo, cancellationToken) ??
            throw new InvalidOperationException("Modelo não encontrado.");
        alvo.Desativar(relogio.GetUtcNow());
        modelos.Atualizar(alvo);
        await unidade.SalvarAlteracoesAsync(cancellationToken);
        return Dto(alvo);
    }

    public async Task<LimiteDeEnvioDto> DefinirLimitesAsync(ProprietarioDaExecucao dono, string projeto, int maximoPorDia,
        int maximoPorDestinatarioPorDia, CancellationToken cancellationToken = default)
    {
        var doProjeto = await ProjetoDoDonoAsync(dono, projeto, cancellationToken);
        var agora = relogio.GetUtcNow();
        var limite = await limites.ObterDoProjetoAsync(doProjeto.Id, cancellationToken);
        if (limite is null)
        {
            limite = new LimiteDeEnvio(doProjeto.Id, maximoPorDia, maximoPorDestinatarioPorDia, dono.IdDoUsuario, agora);
            await limites.AdicionarAsync(limite, cancellationToken);
        }
        else
        {
            limite.Redefinir(maximoPorDia, maximoPorDestinatarioPorDia, dono.IdDoUsuario, agora);
            limites.Atualizar(limite);
        }
        await unidade.SalvarAlteracoesAsync(cancellationToken);
        return new(doProjeto.Chave, limite.MaximoPorDia, limite.MaximoPorDestinatarioPorDia, limite.AtualizadoEm);
    }

    public async Task<bool> SuprimirAsync(ProprietarioDaExecucao autor, string canal, string destinatario, string? motivo,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(autor);
        var supressao = new SupressaoDeDestinatario(canal, destinatario, motivo, autor.Canal, autor.IdDoUsuario, relogio.GetUtcNow());
        if (await supressoes.SuprimidoAsync(supressao.Canal, supressao.Destinatario, cancellationToken)) return false;
        await supressoes.AdicionarAsync(supressao, cancellationToken);
        try
        {
            await unidade.SalvarAlteracoesAsync(cancellationToken);
        }
        catch (ConflitoDeConcorrenciaException)
        {
            // Outra supressão do mesmo destinatário gravou antes: o efeito é o mesmo.
            return false;
        }
        return true;
    }

    // ---- pedido ----

    public async Task<PedidoDeMensagemDto> SolicitarAsync(SolicitacaoDeMensagemDto solicitacao,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(solicitacao);
        if ((solicitacao.Modelo is null) == (solicitacao.TextoLivre is null))
            throw new ArgumentException("Informe um modelo ou um texto livre, nunca os dois.", nameof(solicitacao));
        var canal = ModeloDeMensagem.ExigirCanal(solicitacao.Canal);
        var destinatario = DestinatarioDaMensagem.Normalizar(solicitacao.Destinatario);
        var execucao = await execucoes.ObterPorIdAsync(solicitacao.IdExecucao, cancellationToken) ??
            throw new InvalidOperationException("Execução não encontrada.");
        var idProjeto = await ProjetoDaExecucaoAsync(execucao, cancellationToken);
        CanalOuRecusa(canal);
        await ConferirSupressaoELimitesAsync(idProjeto, canal, destinatario, cancellationToken);

        string conteudo, nomeDoModelo, hashDoModelo;
        if (solicitacao.Modelo is { } nome)
        {
            var (modelo, versao, definicao) = await VersaoAtivaAsync(idProjeto, nome, canal, cancellationToken);
            conteudo = definicao.Preencher(solicitacao.Valores);
            (nomeDoModelo, hashDoModelo) = (modelo.Nome, versao.Hash);
        }
        else
        {
            if (solicitacao.Valores is { Count: > 0 })
                throw new ArgumentException("Texto livre não tem campos.", nameof(solicitacao));
            conteudo = DefinicaoDoModeloDeMensagem.Normalizar(solicitacao.TextoLivre!);
            (nomeDoModelo, hashDoModelo) = (ModeloDeMensagem.NomeDoTextoLivre, HashDoTextoLivre(conteudo));
        }

        var pedido = await gateway.SolicitarAsync(new SolicitacaoDeAcaoDto(CatalogoDeAcoes.EnviarMensagem.Nome, execucao.Id,
            solicitacao.IdEtapa, null, Capacidades(canal),
            Parametros(canal, solicitacao.ChaveDeIdempotencia, conteudo, destinatario, nomeDoModelo, hashDoModelo), solicitacao.Dono),
            cancellationToken);
        // Texto livre pede aprovação individual: a autorização do projeto nem é consultada, e o hash dele nunca é o de um modelo (nem
        // chamando o gateway direto ela o aprova). Modelo aprovado pode usá-la; o que ela não cobre (um modelo com campos, por exemplo)
        // continua pendente para o dono.
        if (solicitacao.Modelo is null || !pedido.Novo || pedido.Aprovacao.Estado != EstadoDaAprovacaoDeAcao.Pendente)
            return new(pedido, null);
        DecisaoDeAcaoDto decisao;
        try
        {
            decisao = await gateway.AprovarPorAutorizacaoPreviaAsync(pedido.Aprovacao.Id, cancellationToken);
        }
        catch (InvalidOperationException recusa)
        {
            // Sem autorização ou sem transação no ledger: o pedido fica pendente para o dono, e o motivo é dito.
            return new(pedido, new DecisaoDeAcaoDto(DesfechoDaDecisaoDeAcao.ForaDaAutorizacao, pedido.Aprovacao) { Motivo = recusa.Message });
        }
        return new(decisao.Aprovacao is { } decidida ? pedido with { Aprovacao = decidida } : pedido, decisao);
    }

    // ---- execução ----

    public async Task<ExecucaoDeAcaoDto?> ExecutarAprovadaAsync(ProprietarioDaExecucao dono, Guid idAprovacao,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(dono);
        var aprovacao = await aprovacoes.ObterPorIdAsync(idAprovacao, cancellationToken);
        if (aprovacao is null || aprovacao.Acao != CatalogoDeAcoes.EnviarMensagem.Nome || !dono.EDono(aprovacao.CanalDoDono, aprovacao.IdDoDono))
            return null;
        // O projeto e o canal conferidos na remontagem são os do envio: as duas fases tratam do mesmo pedido.
        Guid? projetoConferido = null;
        CanalDeMensagens? canalConferido = null;
        var execucao = new ExecucaoDaAcaoProtegida(CatalogoDeAcoes.EnviarMensagem,
            async (gravada, token) =>
            {
                var (payload, idProjeto, adaptador) = await RemontarAsync(gravada, token);
                (projetoConferido, canalConferido) = (idProjeto, adaptador);
                return payload;
            },
            (gravada, token) => EnviarAsync(gravada, projetoConferido!.Value, canalConferido!, token));
        return await gateway.ExecutarAsync(aprovacao.Id, execucao, cancellationToken);
    }

    // O payload com os fatos de agora: o destinatário não está suprimido, o canal tem adaptador, o projeto tem limites e o modelo do
    // pedido ainda está ativo com o mesmo hash. Qualquer falta cancela sem enviar, com o aviso ao dono.
    private async Task<(PayloadDaAcao Payload, Guid IdProjeto, CanalDeMensagens Canal)> RemontarAsync(AprovacaoDeAcao aprovacao,
        CancellationToken cancellationToken)
    {
        var parametros = Lidos(aprovacao);
        var execucao = await execucoes.ObterPorIdAsync(aprovacao.IdExecucao, cancellationToken) ??
            throw new InvalidOperationException("Execução não encontrada.");
        var idProjeto = await ProjetoDaExecucaoAsync(execucao, cancellationToken);
        var adaptador = Adaptador(parametros.Canal) ?? throw new RemontagemRecusadaComAvisoException(MotivosDoEnvio.SemCanal);
        if (await supressoes.SuprimidoAsync(parametros.Canal, parametros.Destinatario, cancellationToken))
            throw new RemontagemRecusadaComAvisoException(MotivosDoEnvio.Suprimido);
        if (await limites.ObterDoProjetoAsync(idProjeto, cancellationToken) is null)
            throw new RemontagemRecusadaComAvisoException(MotivosDoEnvio.SemLimite);
        if (await FaltaNoModeloAsync(aprovacao, idProjeto, cancellationToken) is { } falta)
            throw new RemontagemRecusadaComAvisoException(falta);
        var solicitante = aprovacao.IdVersaoDoSolicitante is { } versao
            ? SolicitanteDaAcao.Agente(versao, aprovacao.HashDaVersaoDoSolicitante!)
            : SolicitanteDaAcao.Dono(aprovacao.CanalDoDono, aprovacao.IdDoDono);
        var payload = PayloadDaAcao.Montar(CatalogoDeAcoes.EnviarMensagem, aprovacao.IdExecucao, aprovacao.IdEtapa, null,
            Capacidades(parametros.Canal), solicitante,
            Parametros(parametros.Canal, parametros.Chave, parametros.Conteudo, parametros.Destinatario, parametros.Modelo,
                parametros.ModeloHash));
        return (payload, idProjeto, adaptador);
    }

    // Reserva antes da rede, conferência no ledger, um envio e o desfecho gravado. Depois da reserva, só a prova do canal dá Enviado
    // ou NaoEnviado; o resto é Incerto, e nada é repetido.
    private async Task<DesfechoDaAcaoProtegida> EnviarAsync(AprovacaoDeAcao aprovacao, Guid idProjeto, CanalDeMensagens adaptador,
        CancellationToken cancellationToken)
    {
        var parametros = Lidos(aprovacao);
        var envio = new EnvioDeMensagem(aprovacao.Id, idProjeto, parametros.Canal, parametros.Destinatario, parametros.Chave,
            Sha256(parametros.Conteudo), relogio.GetUtcNow());
        if (await reservas.ReservarAsync(envio, cancellationToken) is ReservaDeEnvio.Recusada recusada)
            return new DesfechoDaAcaoProtegida.SemEfeito(recusada.Motivo);

        var comando = new ComandoDeEnvioDeMensagem(aprovacao.Id, aprovacao.Hash, envio.Id, parametros.Canal, parametros.Destinatario,
            parametros.Conteudo, parametros.Chave);
        DesfechoDaAcaoProtegida desfecho;
        string? naoAutorizado;
        // Primeiro o modelo, lido no banco depois da reserva: outro escopo pode ter desativado o modelo ou ativado outra versão enquanto
        // esta execução esperava a trava. Por último, sem nenhuma outra espera entre ela e o adaptador, a conferência do ledger e da
        // supressão: o que outro escopo gravar enquanto o modelo é relido ainda é visto, e a mensagem não sai.
        try
        {
            naoAutorizado = await FaltaNoModeloAsync(aprovacao, idProjeto, cancellationToken) ??
                await conferencia.ConferirAsync(comando, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            naoAutorizado = "Não foi possível conferir o modelo, a aprovação no ledger ou a supressão; nada foi enviado.";
        }
        catch (OperationCanceledException)
        {
            naoAutorizado = "Cancelado antes do envio; nada foi enviado.";
        }
        if (naoAutorizado is not null)
        {
            envio.RegistrarNaoEnviado(naoAutorizado, relogio.GetUtcNow());
            desfecho = new DesfechoDaAcaoProtegida.SemEfeito(naoAutorizado);
        }
        else
        {
            ResultadoDoEnvioNoCanal? resultado;
            try
            {
                resultado = await adaptador.EnviarAsync(comando, cancellationToken);
            }
            catch (Exception)
            {
                // Queda, tempo esgotado ou cancelamento no meio do envio: pode ter saído.
                resultado = null;
            }
            var quando = relogio.GetUtcNow();
            switch (resultado)
            {
                case ResultadoDoEnvioNoCanal.Enviada { Prova: { } prova } when ProvaValida(prova):
                    envio.RegistrarEnviado(prova, quando);
                    desfecho = new DesfechoDaAcaoProtegida.Executada($"Mensagem enviada pelo canal {parametros.Canal}; prova {prova}.");
                    break;
                case ResultadoDoEnvioNoCanal.NaoEnviada naoEnviada:
                    var motivo = string.IsNullOrWhiteSpace(naoEnviada.Motivo) ? "O canal recusou a mensagem." : naoEnviada.Motivo;
                    envio.RegistrarNaoEnviado(motivo, quando);
                    desfecho = new DesfechoDaAcaoProtegida.SemEfeito(motivo);
                    break;
                case ResultadoDoEnvioNoCanal.SemProva semProva:
                    envio.RegistrarIncerto(string.IsNullOrWhiteSpace(semProva.Motivo) ? MotivosDoEnvio.SemProva : semProva.Motivo, quando);
                    desfecho = new DesfechoDaAcaoProtegida.Incerta(MotivosDoEnvio.SemProva, null);
                    break;
                default:
                    envio.RegistrarIncerto(MotivosDoEnvio.SemProva, quando);
                    desfecho = new DesfechoDaAcaoProtegida.Incerta(MotivosDoEnvio.SemProva, null);
                    break;
            }
        }
        try
        {
            await reservas.EncerrarAsync(envio, CancellationToken.None);
        }
        catch (Exception)
        {
            // A reserva fica sem desfecho, lida como Incerto: continua contando nos limites e impedindo outra tentativa.
        }
        return desfecho;
    }

    // ---- apoio ----

    private sealed record ParametrosDoEnvio(string Canal, string Chave, string Conteudo, string Destinatario, string Modelo,
        string ModeloHash);

    private static ParametrosDoEnvio Lidos(AprovacaoDeAcao aprovacao)
    {
        string P(string nome) => PayloadDaAcao.Parametro(aprovacao.Payload, nome) ??
            throw new InvalidOperationException($"Pedido sem {nome}.");
        return new(P("canal"), P("chave_de_idempotencia"), P("conteudo"), P("destinatario"), P("modelo"), P("modelo_hash"));
    }

    private static string Parametros(string canal, string chave, string conteudo, string destinatario, string modelo, string hash) =>
        JsonSerializer.Serialize(new Dictionary<string, string>
        {
            ["canal"] = canal, ["chave_de_idempotencia"] = chave, ["conteudo"] = conteudo, ["destinatario"] = destinatario,
            ["modelo"] = modelo, ["modelo_hash"] = hash
        });

    private async Task ConferirSupressaoELimitesAsync(Guid idProjeto, string canal, string destinatario,
        CancellationToken cancellationToken)
    {
        if (await supressoes.SuprimidoAsync(canal, destinatario, cancellationToken))
            throw new InvalidOperationException("O destinatário está suprimido neste canal; nada foi pedido.");
        var limite = await limites.ObterDoProjetoAsync(idProjeto, cancellationToken) ??
            throw new InvalidOperationException("O projeto não tem limites de envio definidos; nada foi pedido.");
        var (noProjeto, paraODestinatario) = await reservas.ContarAsync(idProjeto, canal, destinatario,
            relogio.GetUtcNow() - LimiteDeEnvio.Janela, cancellationToken);
        if (limite.FaltaPara(noProjeto, paraODestinatario) is { } falta)
            throw new InvalidOperationException($"Envio recusado: {falta}; nada foi pedido.");
    }

    private async Task<(ModeloDeMensagem Modelo, VersaoDoModeloDeMensagem Versao, DefinicaoDoModeloDeMensagem Definicao)> VersaoAtivaAsync(
        Guid idProjeto, string nome, string canal, CancellationToken cancellationToken)
    {
        var modelo = await modelos.ObterEstadoGravadoAsync(idProjeto, nome, cancellationToken);
        if (modelo is null || modelo.Canal != canal || modelo.Estado != EstadoDoModeloDeMensagem.Ativo || modelo.IdVersaoAtiva is not { } idVersao)
            throw new InvalidOperationException("Modelo ativo não encontrado para este canal no projeto.");
        var versao = await versoes.ObterPorIdAsync(idVersao, cancellationToken);
        if (versao is null || !modelo.UsaAgora(versao.Hash) || versao.LerIntegra() is not { } definicao)
            throw new InvalidOperationException("A versão ativa do modelo não confere com o hash gravado.");
        return (modelo, versao, definicao);
    }

    // O projeto operacional da demanda da execução (ou da raiz): sem demanda, não há limites nem dono do projeto, e nada é pedido.
    private async Task<Guid> ProjetoDaExecucaoAsync(Execucao execucao, CancellationToken cancellationToken)
    {
        var idDemanda = execucao.IdDemanda;
        if (idDemanda is null && !execucao.Raiz)
            idDemanda = (await execucoes.ObterPorIdAsync(execucao.IdExecucaoRaiz, cancellationToken))?.IdDemanda;
        if (idDemanda is not { } id || await demandas.ObterPorIdAsync(id, cancellationToken) is not { } demanda)
            throw new InvalidOperationException("Mensagem externa só sai de uma execução de demanda de um projeto operacional.");
        return demanda.IdProjeto;
    }

    private async Task<ProjetoOperacional> ProjetoDoDonoAsync(ProprietarioDaExecucao dono, string chave,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(dono);
        var projeto = await projetos.ObterPorChaveAsync(chave, cancellationToken);
        // De outro dono é indistinguível de inexistente.
        if (projeto is null || !dono.EDono(projeto.CanalDoDono, projeto.IdDoDono))
            throw new InvalidOperationException("Projeto não encontrado.");
        return projeto;
    }

    private CanalDeMensagens? Adaptador(string canal)
    {
        foreach (var adaptador in canais)
            if (string.Equals(adaptador.Canal, canal, StringComparison.Ordinal)) return adaptador;
        return null;
    }

    private void CanalOuRecusa(string canal)
    {
        if (Adaptador(canal) is null) throw new InvalidOperationException("Este Worker não tem adaptador para o canal; nada foi pedido.");
    }

    private static bool ProvaValida(string prova) =>
        !string.IsNullOrWhiteSpace(prova) && prova.Length <= EnvioDeMensagem.TamanhoMaximoDaProva && !prova.Any(char.IsControl);

    // O hash de um texto livre tem prefixo próprio: nunca é o SHA-256 do texto, então nenhum modelo aprovado de uma autorização o cobre.
    internal static string HashDoTextoLivre(string conteudo) => Sha256(PrefixoDoTextoLivre + conteudo);

    private const string PrefixoDoTextoLivre = "dante:mensagem:texto-livre\n";

    // O que só a aprovação individual do dono autoriza, conferido na remontagem e de novo antes da rede, qualquer que seja o caminho da
    // aprovação: texto livre (com o hash dele) nunca sai por autorização prévia; e o que ela aprovou é um modelo de texto fixo, com o
    // conteúdo exatamente o texto do hash. Nulo quando confere.
    internal static string? FaltaDeAprovacaoIndividual(AprovacaoDeAcao aprovacao)
    {
        var modelo = PayloadDaAcao.Parametro(aprovacao.Payload, "modelo");
        var hash = PayloadDaAcao.Parametro(aprovacao.Payload, "modelo_hash");
        var conteudo = PayloadDaAcao.Parametro(aprovacao.Payload, "conteudo");
        if (modelo is null || hash is null || conteudo is null) return MotivosDoEnvio.SemAprovacaoIndividual;
        if (modelo == ModeloDeMensagem.NomeDoTextoLivre)
            return aprovacao.IdAutorizacaoPrevia is null && hash == HashDoTextoLivre(conteudo) ? null : MotivosDoEnvio.SemAprovacaoIndividual;
        return aprovacao.IdAutorizacaoPrevia is null || AutorizacaoPrevia.HashDoModelo(conteudo) == hash
            ? null
            : MotivosDoEnvio.SemAprovacaoIndividual;
    }

    // O que o pedido gravado usa do modelo, com os fatos de agora, na remontagem e de novo depois da reserva. Texto livre: só a aprovação
    // individual. Modelo: o estado gravado (sem rastreio) ainda ativo no canal com o hash do pedido, a versão desse hash íntegra e o
    // conteúdo um preenchimento dela (no modelo fixo, o texto byte a byte). Por autorização prévia, só um modelo de texto fixo: um
    // conteúdo com o hash de outra coisa (o JSON da definição com campos, por exemplo) não sai. Nulo quando confere.
    private async Task<string?> FaltaNoModeloAsync(AprovacaoDeAcao aprovacao, Guid idProjeto, CancellationToken cancellationToken)
    {
        if (FaltaDeAprovacaoIndividual(aprovacao) is { } falta) return falta;
        var parametros = Lidos(aprovacao);
        if (parametros.Modelo == ModeloDeMensagem.NomeDoTextoLivre) return null;
        if (await modelos.ObterEstadoGravadoAsync(idProjeto, parametros.Modelo, cancellationToken) is not { } modelo ||
            modelo.Canal != parametros.Canal || !modelo.UsaAgora(parametros.ModeloHash))
            return MotivosDoEnvio.ModeloInativo;
        if (await versoes.ObterPorHashAsync(modelo.Id, parametros.ModeloHash, cancellationToken) is not { } versao ||
            versao.Id != modelo.IdVersaoAtiva || versao.LerIntegra() is not { } definicao || definicao.Hash() != parametros.ModeloHash)
            return MotivosDoEnvio.ModeloInativo;
        // Modelo com campos nunca sai por autorização prévia.
        if (aprovacao.IdAutorizacaoPrevia is not null && !definicao.TextoFixo) return MotivosDoEnvio.SemAprovacaoIndividual;
        // Qualquer que seja a aprovação, o conteúdo é o do modelo: o texto exato do modelo fixo, ou um preenchimento válido do modelo
        // com campos. Conteúdo arbitrário só existe como texto livre, com o nome e o hash dele: um pedido montado direto no gateway com
        // o nome e o hash de um modelo e outro conteúdo não sai, nem com a aprovação individual do dono.
        if (!definicao.ReconhecePreenchimento(parametros.Conteudo)) return MotivosDoEnvio.ConteudoForaDoModelo;
        return null;
    }

    internal static string Sha256(string texto) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(texto)));

    private static ModeloDeMensagemDto Dto(ModeloDeMensagem modelo) =>
        new(modelo.Nome, modelo.Canal, modelo.Estado, modelo.NumeroDaVersaoAtual, modelo.NumeroDaVersaoAtiva, modelo.HashAtivo);

    private static VersaoDoModeloDeMensagemDto Dto(VersaoDoModeloDeMensagem versao)
    {
        var definicao = versao.LerIntegra();
        return new(versao.Numero, versao.Hash, definicao?.TextoFixo ?? false, definicao?.Texto ?? "", definicao?.Campos ?? [],
            definicao?.Links ?? [], versao.CriadaEm, definicao is not null);
    }
}

// Motivos ditos ao dono quando nada é enviado ou o desfecho é incerto (#429, AD-127); nunca levam destinatário nem conteúdo.
public static class MotivosDoEnvio
{
    public const string Suprimido = "O destinatário está suprimido neste canal; nada foi enviado.";
    public const string SemCanal = "Este Worker não tem adaptador para o canal; nada foi enviado.";
    public const string SemLimite = "O projeto não tem limites de envio definidos; nada foi enviado.";
    public const string ModeloInativo = "A versão do modelo usada no pedido não é mais a ativa; nada foi enviado.";
    public const string ConteudoForaDoModelo =
        "O conteúdo do pedido não é o texto do modelo nem um preenchimento dele; nada foi enviado.";
    public const string SemProva = "O canal não provou o envio nem a recusa; o envio não é repetido.";
    public const string SemAprovacaoIndividual =
        "Texto livre ou modelo com campos só sai com a aprovação individual do dono, nunca por autorização prévia; nada foi enviado.";
}

// Conferência no ledger antes da rede (#429, AD-127), no padrão da ConferenciaDeMutacaoAutorizada (#350).
public sealed class ConferenciaDeEnvioAutorizado(IAprovacaoDeAcaoRepository aprovacoes, ISupressaoDeDestinatarioRepository supressoes)
    : IConferenciaDeEnvioAutorizado
{
    public const string NaoAutorizado = "O envio não corresponde a uma mensagem aprovada em execução; nada foi enviado.";

    public async Task<string?> ConferirAsync(ComandoDeEnvioDeMensagem comando, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(comando);
        // A linha gravada, nunca a instância rastreada: o gateway deste escopo já rastreia o pedido EmExecucao, e outro escopo pode tê-lo
        // encerrado (Incerto, por exemplo) enquanto a reserva esperava.
        var aprovacao = await aprovacoes.ObterEstadoGravadoAsync(comando.IdAprovacao, cancellationToken);
        if (aprovacao is not { Estado: EstadoDaAprovacaoDeAcao.EmExecucao } || aprovacao.Acao != CatalogoDeAcoes.EnviarMensagem.Nome ||
            aprovacao.Hash != comando.HashDaAprovacao || MensagensExternasAppService.Sha256(aprovacao.Payload) != aprovacao.Hash ||
            PayloadDaAcao.Parametro(aprovacao.Payload, "canal") != comando.Canal ||
            PayloadDaAcao.Parametro(aprovacao.Payload, "destinatario") != comando.Destinatario ||
            PayloadDaAcao.Parametro(aprovacao.Payload, "conteudo") != comando.Conteudo ||
            PayloadDaAcao.Parametro(aprovacao.Payload, "chave_de_idempotencia") != comando.ChaveDeIdempotencia)
            return NaoAutorizado;
        if (MensagensExternasAppService.FaltaDeAprovacaoIndividual(aprovacao) is { } falta) return falta;
        return await supressoes.SuprimidoAsync(comando.Canal, comando.Destinatario, cancellationToken)
            ? MotivosDoEnvio.Suprimido
            : null;
    }
}
