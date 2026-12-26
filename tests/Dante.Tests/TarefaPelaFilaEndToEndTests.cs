using System.Diagnostics;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using Dante.Application.Agentes;
using Dante.Application.Execucoes;
using Dante.Domain.Execucoes;
using Dante.Infrastructure.Contextos;
using Dante.Worker.Execucoes;
using Dante.Worker.Jobs;
using Dante.Worker.Sessions;
using Dante.Worker.Telegram;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using static Dante.Tests.FilaDuravelPostgreSqlTests;

namespace Dante.Tests;

// #301 integrada à fila da #300, ponta a ponta contra PostgreSQL descartável (DANTE_TEST_POSTGRES): /tarefa grava
// execução, etapa somente leitura, evento e trabalho numa transação; o ProcessadorDaFila real reivindica, o executor de
// Tarefa confere guarda, versão congelada, agente e catálogo, a sessão reservada roda em plan fora de transação e o
// resultado é gravado sob posse antes de chegar ao Telegram. Sessões usam drivers falsos; nenhuma CLI real roda.
[Collection("FilaDuravel")]
public sealed partial class TarefaPelaFilaEndToEndTests
{
    private const string CriarDev =
        "/agente criar dev driver=claude model=opus modo=auto maximo=auto escrita=sim capacidades=implementar repos=@first\nImplemente.";

    [PostgreSqlFact]
    public async Task TarefaPelaFilaRodaSomenteLeituraGravaAntesDeResponderENaoAfetaOsLegados()
    {
        await using var banco = await FilaAsync();
        await using var a = await Ambiente.CriarAsync(banco);
        await a.IniciarAsync();
        Assert.StartsWith("Agente dev criado (v1)", await a.Send(CriarDev, 1));

        var confirmacao = await a.Send("/tarefa dev @first leia o README", 2);
        Assert.Matches(@"^Tarefa E\d+ enfileirada: agente dev v1 \(@first\)\. " + Regex.Escape(MontagemDaTarefa.AvisoDeLeitura) + "$",
            confirmacao);
        var codigo = Regex.Match(confirmacao, @"E\d+").Value;
        var numero = long.Parse(codigo[1..]);

        // Sessão reservada: plan no checkout principal (só leitura), instruções da versão + aviso, modelo da versão.
        var driver = await a.DriverComAsync("turn:leia o README");
        var opcoes = driver.StartOptions!;
        Assert.Equal((AgentPermissionProfile.Plan, a.Primeiro), (opcoes.Profile, opcoes.WorkingDirectory));
        Assert.Contains(MontagemDaTarefa.AvisoDeLeitura, opcoes.ContextInstructions);
        Assert.Contains("Implemente.", opcoes.ContextInstructions);
        Assert.Equal("opus", opcoes.ModelSelection!.Model);
        Assert.Null(a.Sessoes.GetActive(123));

        // Em execução sob posse: execução Tarefa com a versão congelada, etapa de leitura, trabalho reivindicado.
        var emExecucao = await ExecucaoAsync(a.Provider, numero);
        Assert.Equal((TipoDeExecucao.Tarefa, EstadoDaExecucao.EmExecucao, EstadoDaEtapa.EmExecucao, false, PoliticaDeRetomada.Automatica),
            (emExecucao.Tipo, emExecucao.Estado, emExecucao.Etapas[0].Estado, emExecucao.Etapas[0].Escrita,
             emExecucao.Etapas[0].PoliticaDeRetomada));
        Assert.Equal((await a.VersaoAsync("dev")).Id, emExecucao.IdVersaoDoAgente);
        Assert.Equal("leia o README", emExecucao.Objetivo);
        Assert.Equal(EstadoDoTrabalho.Reivindicado, (await TrabalhoAsync(a.Provider, "telegram:123:2")).Estado);

        // Pedido de aprovação: negado pelo executor, nunca mostrado ao usuário.
        driver.Emit(new ApprovalRequestedEvent("up-1", AgentToolKind.Command, "git push"));
        await Eventually(() => driver.Responses.Count == 1);
        Assert.Equal(AgentApprovalDecision.Deny, Assert.IsType<AgentApprovalResponse>(driver.Responses[0].Response).Decision);

        // A mesma mensagem do Telegram entregue de novo não cria outra execução.
        Assert.Equal($"Pedido já recebido como {codigo}.", await a.Send("/tarefa dev @first leia o README", 2));

        driver.Emit(new MessageCompletedEvent("m1", "Análise do README pronta."));
        driver.Emit(new TurnCompletedEvent(AgentTurnOutcome.Completed));
        Assert.Equal($"Tarefa {codigo} (dev v1, @first) concluída.\n\nAnálise do README pronta.", await a.ProximaAsync());
        // Quando a resposta chega, o resultado já está gravado.
        var final = await ExecucaoAsync(a.Provider, numero);
        Assert.Equal((EstadoDaExecucao.Concluida, EstadoDaEtapa.Concluida), (final.Estado, final.Etapas[0].Estado));
        Assert.Equal(EstadoDoTrabalho.Concluido, (await TrabalhoAsync(a.Provider, "telegram:123:2")).Estado);
        await Eventually(() => driver.Disposed);
        Assert.Single(a.Drivers.Created);

        // Legados intactos: mensagem comum abre a sessão comum (a da tarefa nunca foi a ativa) e /claude segue pela
        // fila de jobs, com as mesmas respostas.
        a.Enviar("olá", 3);
        var comum = await a.DriverComAsync("turn:olá");
        Assert.Equal(AgentPermissionProfile.Manual, comum.StartOptions!.Profile);
        Assert.Null(comum.StartOptions.ContextInstructions);
        Assert.Null(a.Sessoes.GetActive(123)!.RegisteredAgent);
        var job = await a.Send("/claude teste", 4);
        Assert.Matches(@"^Claude iniciado\. Job ID: J\d{6} \(General\)", job);
        Assert.StartsWith($"Claude concluído. Job {job.Split("Job ID: ")[1][..7]}", await a.ProximaAsync());
    }

    // Fail-closed antes de qualquer processo: guarda de escrita, versão divergente da registrada, catálogo indisponível
    // (transitório: backoff, sem executar) e agente desativado. Nenhuma sessão é aberta.
    [PostgreSqlFact]
    public async Task TarefaRecusadaAntesDeIniciarNaoAbreSessao()
    {
        await using var banco = await FilaAsync();
        await using var a = await Ambiente.CriarAsync(banco);
        await a.IniciarAsync(processador: false);
        Assert.StartsWith("Agente dev criado (v1)", await a.Send(CriarDev, 1));
        var codigos = new List<string>();
        for (var mensagem = 2; mensagem <= 4; mensagem++)
            codigos.Add(Regex.Match(await a.Send("/tarefa dev @first leia", mensagem), @"E\d+").Value);
        long Numero(int i) => long.Parse(codigos[i][1..]);

        // Adulterações que nenhum caminho do D.A.N.T.E. produz: o executor recusa mesmo assim.
        await Executar(banco, $"UPDATE orquestracao.etapas_da_execucao SET escrita = true WHERE id_execucao = " +
            $"(SELECT id FROM orquestracao.execucoes WHERE numero = {Numero(0)})");
        await Executar(banco, $"UPDATE orquestracao.etapas_da_execucao SET modelo = 'sonnet' WHERE id_execucao = " +
            $"(SELECT id FROM orquestracao.execucoes WHERE numero = {Numero(1)})");
        a.Catalogo.Falha = true;
        await a.IniciarProcessadorAsync();

        var avisos = new[] { await a.ProximaAsync(), await a.ProximaAsync() };
        Assert.Contains(avisos, aviso => aviso.StartsWith($"Tarefa {codigos[0]} não foi iniciada:") && aviso.Contains("worktree"));
        Assert.Contains($"Tarefa {codigos[1]} não foi iniciada: a versão do agente registrada na execução difere da do pedido.", avisos);
        // Catálogo fora: transitório, devolvido com backoff contando tentativa; nada roda.
        await PollAsync(async () => (await TrabalhoAsync(a.Provider, "telegram:123:4")) is { Tentativas: >= 1, UltimoErro: "InvalidOperationException" });
        Assert.Empty(a.Drivers.Created);

        // Agente desativado enquanto a tarefa espera: recusada quando o catálogo volta.
        Assert.StartsWith("Agente dev desativado", await a.Send("/agente desativar dev", 5));
        a.Catalogo.Falha = false;
        var desativado = await a.ProximaAsync();
        Assert.StartsWith($"Tarefa {codigos[2]} não foi iniciada:", desativado);
        Assert.Contains("desativado", desativado);
        Assert.Empty(a.Drivers.Created);
        foreach (var i in new[] { 0, 1, 2 })
            Assert.Equal(EstadoDaExecucao.Falhou, (await ExecucaoAsync(a.Provider, Numero(i))).Estado);
    }

    // Reinício do Worker: o pedido de uma tarefa só existe na memória do boot que a recebeu; o novo boot a cancela com
    // aviso e nunca a executa às cegas.
    [PostgreSqlFact]
    public async Task TarefaDeUmBootAnteriorECanceladaComAvisoENuncaExecutada()
    {
        await using var banco = await FilaAsync();
        await using var a = await Ambiente.CriarAsync(banco, IdentidadeDoProcessador.DoProcessoAtual() with { Boot = Guid.NewGuid() });
        await a.IniciarAsync(processador: false);
        Assert.StartsWith("Agente dev criado (v1)", await a.Send(CriarDev, 1));
        var codigo = Regex.Match(await a.Send("/tarefa dev @first leia", 2), @"E\d+").Value;

        var novoBoot = new ExecutorDeTarefasDaFila(a.Escopos, a.Jobs, a.Espelho, a.Sinal,
            NullLogger<ExecutorDeTarefasDaFila>.Instance, a.Api);
        var processador = new ProcessadorDaFila(a.Escopos, IdentidadeDoProcessador.DoProcessoAtual(), Rapidas, a.Sinal,
            [novoBoot], new MetricasDaFila(), NullLogger<ProcessadorDaFila>.Instance);
        await processador.StartAsync(CancellationToken.None);
        try
        {
            Assert.Equal($"Tarefa {codigo} não pôde continuar depois do reinício do Worker e foi cancelada: o pedido da " +
                "tarefa não é guardado. Reenvie se ainda precisar.", await a.ProximaAsync());
        }
        finally
        {
            await processador.StopAsync(CancellationToken.None);
        }
        Assert.Empty(a.Drivers.Created);
        Assert.Equal(EstadoDaExecucao.Cancelada, (await ExecucaoAsync(a.Provider, long.Parse(codigo[1..]))).Estado);
    }

    // Fencing: outro processador assumiu o trabalho (geração nova) enquanto a sessão rodava. A posse local cai, a sessão é
    // encerrada e nada é gravado nem respondido; a retomada Automatica roda de novo no mesmo boot e só ela entrega.
    [PostgreSqlFact]
    public async Task PossePerdidaDuranteATarefaNaoGravaNemRespondeERetomaAutomaticamente()
    {
        await using var banco = await FilaAsync();
        await using var a = await Ambiente.CriarAsync(banco);
        await a.IniciarAsync();
        Assert.StartsWith("Agente dev criado (v1)", await a.Send(CriarDev, 1));
        var codigo = Regex.Match(await a.Send("/tarefa dev @first leia", 2), @"E\d+").Value;
        var numero = long.Parse(codigo[1..]);
        var primeiro = await a.DriverComAsync("turn:leia");

        await Executar(banco, "UPDATE orquestracao.trabalhos_da_fila SET geracao = geracao + 1 " +
                              "WHERE chave_de_deduplicacao = 'telegram:123:2'");
        await Eventually(() => primeiro.Disposed);
        primeiro.Emit(new MessageCompletedEvent("m1", "resposta que não pode sair"));
        Assert.Equal(EstadoDaEtapa.EmExecucao, (await ExecucaoAsync(a.Provider, numero)).Etapas[0].Estado);

        // Lease vencido: a política Automatica retoma a leitura com o pedido que este processo ainda tem.
        Assert.Equal($"Tarefa {codigo} foi interrompida e será retomada automaticamente.", await a.ProximaAsync());
        var segundo = await a.DriverComAsync("turn:leia", ignorar: primeiro);
        segundo.Emit(new MessageCompletedEvent("m1", "resposta da retomada"));
        segundo.Emit(new TurnCompletedEvent(AgentTurnOutcome.Completed));
        Assert.Equal($"Tarefa {codigo} (dev v1, @first) concluída.\n\nresposta da retomada", await a.ProximaAsync());
        var final = await ExecucaoAsync(a.Provider, numero);
        Assert.Equal((EstadoDaExecucao.Concluida, 2), (final.Estado, final.Etapas[0].Tentativa));
    }

    private static async Task Eventually(Func<bool> condicao)
    {
        for (var i = 0; i < 600 && !condicao(); i++) await Task.Delay(25);
        Assert.True(condicao(), "A condição esperada não ocorreu a tempo.");
    }

    private static Task PollAsync(Func<Task<bool>> condicao) => FilaDuravelPostgreSqlTests.Eventually(condicao);

    // Worker mínimo: banco descartável, ledger + fila + cadastro reais, processador real com os executores de job e de
    // tarefa, Telegram e sessões falsos.
    // #305: os comandos chamam os casos de uso da Application. Consulta sem diretório; /cancel E… de uma tarefa em
    // execução grava só o pedido, e o dono da posse encerra a sessão reservada e grava Cancelada; um único aviso, nenhum
    // resultado entregue e nenhuma reexecução.
    [PostgreSqlFact]
    public async Task TarefaEmExecucaoEAcompanhadaECanceladaPeloTelegramUmaVez()
    {
        await using var banco = await FilaAsync();
        await using var a = await Ambiente.CriarAsync(banco);
        await a.IniciarAsync();
        Assert.StartsWith("Agente dev criado (v1)", await a.Send(CriarDev, 1));
        var codigo = Regex.Match(await a.Send("/tarefa dev @first leia o README", 2), @"E\d+").Value;
        var numero = long.Parse(codigo[1..]);
        var driver = await a.DriverComAsync("turn:leia o README");
        await PollAsync(async () => (await ExecucaoAsync(a.Provider, numero)).Estado == EstadoDaExecucao.EmExecucao);

        var lista = await a.Send("/execucoes", 3);
        Assert.Contains($"{codigo} · tarefa · dev v1 · em execução · etapa 1/1", lista);
        var detalhe = await a.Send($"/execucao {codigo}", 4);
        Assert.Contains("Contexto: @first", detalhe);
        Assert.Contains("Pedido: leia o README", detalhe);
        // A etapa aponta para a sessão reservada que a executa: o S… exibido é o da sessão real no ledger, do dono,
        // vinculada sob posse antes do turno.
        var sessao = Regex.Match(detalhe, @"1\. em execução · tentativa 1 · claude opus · leitura · sessão (S\d{6})");
        Assert.True(sessao.Success, detalhe);
        var emCurso = await ExecucaoAsync(a.Provider, numero);
        await using (var escopo = a.Provider.CreateAsyncScope())
        {
            var registrada = await escopo.ServiceProvider.GetRequiredService<ILedgerDeExecucoesAppService>()
                .ObterSessaoAsync(long.Parse(sessao.Groups[1].Value[1..]));
            Assert.NotNull(registrada);
            Assert.Equal((sessao.Groups[1].Value, "telegram", 123L, emCurso.Etapas[0].IdSessaoDeAgente),
                (registrada!.Codigo, registrada.Canal, registrada.IdDoDono, (Guid?)registrada.Id));
            Assert.Equal(AgentPermissionProfile.Plan, registrada.Perfil);
        }
        Assert.Contains($"Cancelar: /cancel {codigo} [motivo]", detalhe);
        Assert.DoesNotContain(a.Primeiro, detalhe);
        Assert.Equal("Nenhuma execução aguardando.", await a.Send("/aguardando", 5));
        Assert.Contains("Execuções: 1 em andamento, 0 aguardando (/execucoes, /aguardando).", await a.Send("/status", 6));

        Assert.Equal($"Cancelamento de {codigo} solicitado. A execução em andamento será encerrada e você receberá um aviso.",
            await a.Send($"/cancel {codigo} mudei de ideia", 7));
        Assert.Equal($"Tarefa {codigo} cancelada (Cancelada pelo dono: mudei de ideia). Nenhum resultado será entregue.",
            await a.ProximaAsync());
        await Eventually(() => driver.Disposed);
        var final = await ExecucaoAsync(a.Provider, numero);
        Assert.Equal((EstadoDaExecucao.Cancelada, EstadoDaEtapa.Cancelada), (final.Estado, final.Etapas[0].Estado));
        Assert.Equal(EstadoDoTrabalho.Descartado, (await TrabalhoAsync(a.Provider, "telegram:123:2")).Estado);

        // Nada mais chega: o turno que terminaria depois não entrega resultado, e a etapa não roda de novo.
        driver.Emit(new MessageCompletedEvent("m1", "tarde demais"));
        driver.Emit(new TurnCompletedEvent(AgentTurnOutcome.Completed));
        Assert.Equal($"{codigo} já está encerrada (cancelada).", await a.Send($"/cancel {codigo}", 8));
        Assert.Single(a.Drivers.Created);
        Assert.Contains($"{codigo} · tarefa · dev v1 · cancelada", await a.Send("/execucoes", 9));
        // O vínculo sobrevive ao cancelamento, e o encerramento da sessão segue normal.
        Assert.Contains($"sessão {sessao.Groups[1].Value}", await a.Send($"/execucao {codigo}", 10));
    }

    [PostgreSqlFact]
    public async Task TarefaNaFilaCanceladaPeloTelegramNuncaAbreSessao()
    {
        await using var banco = await FilaAsync();
        await using var a = await Ambiente.CriarAsync(banco);
        await a.IniciarAsync(processador: false);
        Assert.StartsWith("Agente dev criado (v1)", await a.Send(CriarDev, 1));
        var codigo = Regex.Match(await a.Send("/tarefa dev @first leia", 2), @"E\d+").Value;
        var aguardando = await a.Send("/aguardando", 3);
        Assert.Contains($"{codigo} · tarefa · dev v1 · pendente", aguardando);
        Assert.Contains("na fila, aguardando um slot de execução", aguardando);
        Assert.DoesNotContain("posição", aguardando);
        Assert.Contains("Execuções: 0 em andamento, 1 aguardando", await a.Send("/status", 4));

        Assert.Equal($"{codigo} cancelada. Nenhum processo foi iniciado.", await a.Send($"/cancel {codigo}", 5));
        Assert.Equal("Execução E999999 não encontrada. Veja /execucoes.", await a.Send("/cancel E999999", 6));
        await a.IniciarProcessadorAsync();
        await Task.Delay(1000);
        Assert.Empty(a.Drivers.Created);
        // Nenhum aviso extra: a próxima mensagem é a resposta do próximo comando.
        Assert.Equal("Nenhuma execução aguardando.", await a.Send("/aguardando", 7));
        Assert.Equal(EstadoDaExecucao.Cancelada, (await ExecucaoAsync(a.Provider, long.Parse(codigo[1..]))).Estado);
    }

    // ---- #307: tarefa de escrita em worktrees (AD-71) ----

    private const string CriarCodexDev =
        "/agente criar dev driver=codex model=fake-mini modo=auto maximo=auto escrita=sim capacidades=implementar " +
        "repos=@first,@second\nImplemente.";

    // Pedido explícito, worktree por repositório (principal e vinculado) reservada, criada e validada antes da sessão; a
    // sessão confinada recebe só as worktrees; o checkout principal fica byte a byte igual; a worktree com alterações é
    // preservada e a limpa removida, sem apagar branch.
    [PostgreSqlFact]
    public async Task TarefaDeEscritaRodaSoNasWorktreesConfinadaEPreservaAsAlteracoes()
    {
        await using var banco = await FilaAsync();
        await using var a = await Ambiente.CriarAsync(banco);
        Assert.True(a.Registro.Link("@first", "@second"));
        var impressoes = (RepositorioGitDeTeste.Impressao(a.Primeiro), RepositorioGitDeTeste.Impressao(a.Segundo));
        await a.IniciarAsync();
        Assert.StartsWith("Agente dev criado (v1)", await a.Send(CriarCodexDev, 1));

        var confirmacao = await a.Send("/tarefa dev @first escrever crie o arquivo", 2);
        Assert.Matches(@"^Tarefa E\d+ enfileirada: agente dev v1 \(@first \+ @second\)\. " +
            Regex.Escape(MontagemDaTarefa.AvisoDeEscrita) + "$", confirmacao);
        var codigo = Regex.Match(confirmacao, @"E\d+").Value;
        var numero = long.Parse(codigo[1..]);
        var principal = Path.Combine(a.RaizDasWorktrees, "first", codigo);
        var vinculada = Path.Combine(a.RaizDasWorktrees, "second", codigo);

        var driver = await a.DriverComAsync("turn:crie o arquivo");
        var opcoes = driver.StartOptions!;
        Assert.Equal((true, AgentPermissionProfile.Auto, principal), (opcoes.EscritaConfinada, opcoes.Profile, opcoes.WorkingDirectory));
        Assert.Equal([vinculada], opcoes.AdditionalDirectories);
        // Os checkouts principais só vão à CLI como projetos não confiáveis (para ela não gravar confiança neles).
        Assert.Equal([a.Primeiro, a.Segundo], opcoes.ProjetosNaoConfiaveis);
        // Ferramentas de build do sandbox (AD-146): só as do principal, nunca as do vinculado.
        Assert.Equal("@first", opcoes.Projeto);
        Assert.Empty(opcoes.ToolServers ?? []);
        Assert.Contains(MontagemDaTarefa.AvisoDeEscrita, opcoes.ContextInstructions);
        Assert.DoesNotContain(a.Primeiro + Path.DirectorySeparatorChar, opcoes.ContextInstructions + Path.DirectorySeparatorChar);
        foreach (var caminho in opcoes.AdditionalDirectories!.Prepend(opcoes.WorkingDirectory))
            Assert.DoesNotContain(caminho, new[] { a.Primeiro, a.Segundo });
        Assert.Equal($"dante/dev/e{numero}", RepositorioGitDeTeste.Git(principal, "branch", "--show-current"));

        var emCurso = await ExecucaoAsync(a.Provider, numero);
        Assert.Equal((EstadoDaExecucao.EmExecucao, true, PoliticaDeRetomada.ComConfirmacao),
            (emCurso.Estado, emCurso.Etapas[0].Escrita, emCurso.Etapas[0].PoliticaDeRetomada));
        var reservas = await ReservasAsync(a, emCurso.Id);
        Assert.Equal([("@first", true, EstadoDaReservaDeWorktree.Pronta), ("@second", false, EstadoDaReservaDeWorktree.Pronta)],
            reservas.Select(r => (r.Alias, r.Principal, r.Estado)));

        // O "agente" escreve na worktree principal; a vinculada fica intacta.
        File.WriteAllText(Path.Combine(principal, "novo.txt"), "feito pelo agente\n");
        driver.Emit(new MessageCompletedEvent("m1", "Arquivo criado."));
        driver.Emit(new TurnCompletedEvent(AgentTurnOutcome.Completed));
        Assert.Equal($"Tarefa {codigo} (dev v1, @first + @second) [worktree: @first dante/dev/e{numero}, @second " +
            $"dante/dev/e{numero}] concluída.\n\nArquivo criado.", await a.ProximaAsync());

        await PollAsync(async () => (await ReservasAsync(a, emCurso.Id)).All(r => r.Estado is EstadoDaReservaDeWorktree.Preservada or EstadoDaReservaDeWorktree.Removida));
        var finais = await ReservasAsync(a, emCurso.Id);
        Assert.Equal((EstadoDaReservaDeWorktree.Preservada, "Preservada: há alterações não commitadas."), (finais[0].Estado, finais[0].Motivo));
        Assert.Equal(EstadoDaReservaDeWorktree.Removida, finais[1].Estado);
        Assert.True(File.Exists(Path.Combine(principal, "novo.txt")));
        Assert.False(Directory.Exists(vinculada));
        Assert.Contains($"dante/dev/e{numero}", RepositorioGitDeTeste.Git(a.Segundo, "branch", "--list", "dante/*"));
        Assert.False(File.Exists(Path.Combine(a.Primeiro, "novo.txt")));
        Assert.Equal(impressoes, (RepositorioGitDeTeste.Impressao(a.Primeiro), RepositorioGitDeTeste.Impressao(a.Segundo)));
    }

    // Recusas antes de enfileirar: Claude não escreve (sem confinamento de filesystem), escrita sem @alias explícito,
    // agente sem a capacidade implementar. Nada é gravado e nenhuma sessão é aberta. A leitura continua igual.
    [PostgreSqlFact]
    public async Task EscritaRecusadaAntesDeEnfileirarParaClaudeSemAliasOuSemImplementar()
    {
        await using var banco = await FilaAsync();
        await using var a = await Ambiente.CriarAsync(banco);
        await a.IniciarAsync();
        Assert.StartsWith("Agente dev criado (v1)", await a.Send(CriarDev, 1));
        Assert.Equal(ConfinamentoDeEscrita.RecusaDoClaude, await a.Send("/tarefa dev @first escrever corrija", 2));
        Assert.StartsWith("Agente leitor criado (v1)", await a.Send(
            "/agente criar leitor driver=codex model=fake-mini modo=auto maximo=auto escrita=sim capacidades=revisar repos=*", 3));
        Assert.Contains("capacidade implementar", await a.Send("/tarefa leitor @first escrever corrija", 4));
        Assert.Equal("Tarefa de escrita exige o repositório explícito: /tarefa <handle> @alias escrever <pedido>.",
            await a.Send("/tarefa leitor escrever corrija", 5));
        Assert.Equal(0L, await Escalar(banco, "SELECT count(*) FROM orquestracao.execucoes"));
        Assert.Empty(a.Drivers.Created);
        // "escrevera" não é o marcador: segue como leitura.
        Assert.Contains(MontagemDaTarefa.AvisoDeLeitura, await a.Send("/tarefa dev @first escrevera algo?", 6));
    }

    // #343 (AD-79): com a capacidade conferida pelo host (composição opt-in do sandbox de SO com o Claude autorizado), o
    // mesmo agente versionado Claude que era recusado escreve pelo mesmo caminho do Codex: worktree reservada, sessão
    // reservada confinada, checkout principal intacto. O papel não muda nada: a capacidade vem do host.
    [PostgreSqlFact]
    public async Task ClaudeComEscritaAutorizadaPeloHostEscreveSoNaWorktreeConfinada()
    {
        await using var banco = await FilaAsync();
        await using var a = await Ambiente.CriarAsync(banco, confinamento: SandboxDeSoTests.ClaudeAutorizado);
        var impressao = RepositorioGitDeTeste.Impressao(a.Primeiro);
        await a.IniciarAsync();
        Assert.StartsWith("Agente dev criado (v1)", await a.Send(CriarDev, 1));

        var confirmacao = await a.Send("/tarefa dev @first escrever crie o arquivo", 2);
        Assert.Matches(@"^Tarefa E\d+ enfileirada: agente dev v1 \(@first\)\. " + Regex.Escape(MontagemDaTarefa.AvisoDeEscrita) + "$",
            confirmacao);
        var codigo = Regex.Match(confirmacao, @"E\d+").Value;
        var principal = Path.Combine(a.RaizDasWorktrees, "first", codigo);
        var driver = await a.DriverComAsync("turn:crie o arquivo");
        var opcoes = driver.StartOptions!;
        // O driver é o do Claude: a sessão de escrita foi aberta para o provider que o host autorizou.
        Assert.Same(AgentDriverCapabilities.Claude, Assert.Single(a.Drivers.Created).Capabilities);
        Assert.Equal((true, AgentPermissionProfile.Auto, principal), (opcoes.EscritaConfinada, opcoes.Profile, opcoes.WorkingDirectory));
        Assert.Empty(opcoes.ToolServers ?? []);
        Assert.Equal([a.Primeiro], opcoes.ProjetosNaoConfiaveis);

        File.WriteAllText(Path.Combine(principal, "novo.txt"), "feito pelo agente\n");
        driver.Emit(new MessageCompletedEvent("m1", "Arquivo criado."));
        driver.Emit(new TurnCompletedEvent(AgentTurnOutcome.Completed));
        Assert.EndsWith("concluída.\n\nArquivo criado.", await a.ProximaAsync());
        Assert.False(File.Exists(Path.Combine(a.Primeiro, "novo.txt")));
        Assert.Equal(impressao, RepositorioGitDeTeste.Impressao(a.Primeiro));
    }

    // #343: autorização revogada entre o pedido e a execução (o pedido foi montado com o Claude autorizado; o executor e
    // o SessionRegistry deste Worker não o autorizam). O executor recusa antes de reservar worktree e de abrir sessão.
    [PostgreSqlFact]
    public async Task EscritaDoClaudeRevogadaNoHostFalhaSemWorktreeNemSessao()
    {
        await using var banco = await FilaAsync();
        await using var a = await Ambiente.CriarAsync(banco, confinamento: SandboxDeSoTests.ClaudeAutorizado,
            confinamentoDaExecucao: ConfinamentoDeEscrita.Padrao);
        await a.IniciarAsync();
        Assert.StartsWith("Agente dev criado (v1)", await a.Send(CriarDev, 1));
        var codigo = Regex.Match(await a.Send("/tarefa dev @first escrever corrija", 2), @"E\d+").Value;
        Assert.NotEmpty(codigo);

        Assert.Contains(codigo, await a.ProximaAsync());
        var execucao = await ExecucaoAsync(a.Provider, long.Parse(codigo[1..]));
        Assert.Equal(EstadoDaExecucao.Falhou, execucao.Estado);
        Assert.Empty(a.Drivers.Created);
        Assert.Empty(await ReservasAsync(a, execucao.Id));
        Assert.False(Directory.Exists(Path.Combine(a.RaizDasWorktrees, "first", codigo)));
    }

    // Cancelamento pelo dono durante a escrita: a sessão é encerrada, nada é entregue, a etapa não roda de novo, e a
    // limpeza preserva a worktree alterada.
    [PostgreSqlFact]
    public async Task CancelamentoDuranteAEscritaEncerraASessaoELiberaAWorktree()
    {
        await using var banco = await FilaAsync();
        await using var a = await Ambiente.CriarAsync(banco);
        var impressao = RepositorioGitDeTeste.Impressao(a.Primeiro);
        await a.IniciarAsync();
        Assert.StartsWith("Agente dev criado (v1)", await a.Send(CriarCodexDev, 1));
        var codigo = Regex.Match(await a.Send("/tarefa dev @first escrever altere", 2), @"E\d+").Value;
        var numero = long.Parse(codigo[1..]);
        var driver = await a.DriverComAsync("turn:altere");
        File.WriteAllText(Path.Combine(driver.StartOptions!.WorkingDirectory, "parcial.txt"), "meio caminho\n");

        Assert.StartsWith($"Cancelamento de {codigo} solicitado.", await a.Send($"/cancel {codigo} parei", 3));
        Assert.StartsWith($"Tarefa {codigo} cancelada", await a.ProximaAsync());
        await Eventually(() => driver.Disposed);
        var id = (await ExecucaoAsync(a.Provider, numero)).Id;
        await PollAsync(async () => (await ReservasAsync(a, id)).Single().Estado == EstadoDaReservaDeWorktree.Preservada);
        Assert.Equal(EstadoDaExecucao.Cancelada, (await ExecucaoAsync(a.Provider, numero)).Estado);
        Assert.Single(a.Drivers.Created);
        Assert.Equal(impressao, RepositorioGitDeTeste.Impressao(a.Primeiro));
    }

    // Limite global operacional = 1, no banco: mesmo com dois slots livres no processador, a segunda escrita espera na
    // fila sem contar tentativa e só começa depois da primeira.
    [PostgreSqlFact]
    public async Task SegundaEscritaEsperaACapacidadeSemContarTentativa()
    {
        await using var banco = await FilaAsync();
        await using var a = await Ambiente.CriarAsync(banco);
        await a.IniciarAsync(slots: 2);
        Assert.StartsWith("Agente dev criado (v1)", await a.Send(CriarCodexDev, 1));
        var primeira = Regex.Match(await a.Send("/tarefa dev @first escrever primeira", 2), @"E\d+").Value;
        var driver = await a.DriverComAsync("turn:primeira");
        var segunda = Regex.Match(await a.Send("/tarefa dev @second escrever segunda", 3), @"E\d+").Value;
        await PollAsync(async () => (await TrabalhoAsync(a.Provider, "telegram:123:3")).UltimoErro == "capacidade de worktrees");
        // Vários ciclos de espera (300 ms cada): contando tentativa, as 5 já teriam se esgotado.
        await Task.Delay(TimeSpan.FromSeconds(2));
        var esperando = await TrabalhoAsync(a.Provider, "telegram:123:3");
        Assert.Contains(esperando.Estado, new[] { EstadoDoTrabalho.Pendente, EstadoDoTrabalho.Reivindicado });
        Assert.True(esperando.Tentativas <= 1, $"tentativas: {esperando.Tentativas}");
        Assert.Equal(EstadoDaExecucao.Pendente, (await ExecucaoAsync(a.Provider, long.Parse(segunda[1..]))).Estado);
        Assert.Single(a.Drivers.Created);

        driver.Emit(new TurnCompletedEvent(AgentTurnOutcome.Completed));
        Assert.StartsWith($"Tarefa {primeira} ", await a.ProximaAsync());
        var outro = await a.DriverComAsync("turn:segunda", driver);
        Assert.Equal(Path.Combine(a.RaizDasWorktrees, "second", segunda), outro.StartOptions!.WorkingDirectory);
    }

    // Uma worktree que não pode ser criada (diretório do alias é um link): nenhum agente começa, a outra worktree é
    // liberada e removida, a que falhou fica registrada e nada do lado de fora é apagado.
    [PostgreSqlFact]
    public async Task WorktreeQueNaoPodeSerCriadaImpedeOAgenteEmTodosOsRepositorios()
    {
        await using var banco = await FilaAsync();
        await using var a = await Ambiente.CriarAsync(banco);
        Assert.True(a.Registro.Link("@first", "@second"));
        var impressoes = (RepositorioGitDeTeste.Impressao(a.Primeiro), RepositorioGitDeTeste.Impressao(a.Segundo));
        var externo = Path.Combine(Path.GetDirectoryName(a.RaizDasWorktrees)!, "externo");
        Directory.CreateDirectory(externo);
        Directory.CreateDirectory(a.RaizDasWorktrees);
        Directory.CreateSymbolicLink(Path.Combine(a.RaizDasWorktrees, "second"), externo);
        await a.IniciarAsync();
        Assert.StartsWith("Agente dev criado (v1)", await a.Send(CriarCodexDev, 1));
        var codigo = Regex.Match(await a.Send("/tarefa dev @first escrever x", 2), @"E\d+").Value;
        var aviso = await a.ProximaAsync();
        Assert.StartsWith($"Tarefa {codigo} não foi iniciada: worktree de @second:", aviso);
        Assert.Contains("link", aviso);
        Assert.Empty(a.Drivers.Created);
        var execucao = await ExecucaoAsync(a.Provider, long.Parse(codigo[1..]));
        Assert.Equal(EstadoDaExecucao.Falhou, execucao.Estado);
        await PollAsync(async () => (await ReservasAsync(a, execucao.Id)).Any(r => r.Estado == EstadoDaReservaDeWorktree.Removida));
        var reservas = await ReservasAsync(a, execucao.Id);
        Assert.Equal([EstadoDaReservaDeWorktree.Removida, EstadoDaReservaDeWorktree.Falhou], reservas.Select(r => r.Estado));
        Assert.Empty(Directory.EnumerateFileSystemEntries(externo));
        Assert.False(Directory.Exists(Path.Combine(a.RaizDasWorktrees, "first", codigo)));
        Assert.Equal(impressoes, (RepositorioGitDeTeste.Impressao(a.Primeiro), RepositorioGitDeTeste.Impressao(a.Segundo)));
        File.Delete(Path.Combine(a.RaizDasWorktrees, "second"));
    }

    private static async Task<IReadOnlyList<WorktreeDaExecucaoDto>> ReservasAsync(Ambiente a, Guid idExecucao)
    {
        await using var escopo = a.Provider.CreateAsyncScope();
        return await escopo.ServiceProvider.GetRequiredService<IReservasDeWorktreeAppService>().ListarDaExecucaoAsync(idExecucao);
    }

    private sealed class Ambiente : IAsyncDisposable
    {
        private readonly string raiz = Path.Combine(Path.GetTempPath(), "dante-tarefa-" + Guid.NewGuid().ToString("N"));
        private readonly List<IAsyncDisposable> descartaveis = [];
        private TelegramPollingService? servico;
        private ProcessadorDaFila? processador;
        private ExecutorDeJobsDaFila? executorDeJobs;
        private ExecutorDeTarefasDaFila? executorDeTarefas;
        private IdentidadeDoProcessador identidade = IdentidadeDoProcessador.DoProcessoAtual();
        // #343: capacidade de escrita do host. A da montagem (Telegram e fila) e a da execução (executor e
        // SessionRegistry) podem diferir para simular a revogação entre o pedido e a execução.
        private ConfinamentoDeEscrita confinamentoDaMontagem = ConfinamentoDeEscrita.Padrao;
        private ConfinamentoDeEscrita confinamentoDaExecucao = ConfinamentoDeEscrita.Padrao;

        public ServiceProvider Provider { get; private set; } = null!;
        public IServiceScopeFactory Escopos => Provider.GetRequiredService<IServiceScopeFactory>();
        public EspelhoDoLedger Espelho { get; private set; } = null!;
        public JobRegistry Jobs { get; private set; } = null!;
        public SinalDaFila Sinal { get; } = new();
        public BotDeTeste Api { get; } = new();
        public FakeSessionDriverFactory Drivers { get; } = new();
        // #511: tudo o que o Telegram, o executor de tarefas, o processador e o registro de sessões registram em log.
        public LogsDeTeste Logs { get; } = new();
        public CatalogoDeModelosFixo Catalogo { get; } = new();
        public SessionRegistry Sessoes { get; private set; } = null!;
        public string Primeiro { get; private set; } = "";
        public string Segundo { get; private set; } = "";
        public RepositoryRegistry Registro { get; private set; } = null!;
        // #307: worktrees de escrita sob o diretório temporário do teste; espera curta quando a capacidade está ocupada.
        public string RaizDasWorktrees => Path.Combine(raiz, "worktrees");
        public OpcoesDeWorktrees OpcoesDeWorktrees => new() { Raiz = RaizDasWorktrees, EsperaPorCapacidade = TimeSpan.FromMilliseconds(300) };

        public static async Task<Ambiente> CriarAsync(Banco banco, IdentidadeDoProcessador? identidade = null,
            ConfinamentoDeEscrita? confinamento = null, ConfinamentoDeEscrita? confinamentoDaExecucao = null)
        {
            var ambiente = new Ambiente();
            if (identidade is not null) ambiente.identidade = identidade;
            ambiente.confinamentoDaMontagem = confinamento ?? ConfinamentoDeEscrita.Padrao;
            ambiente.confinamentoDaExecucao = confinamentoDaExecucao ?? ambiente.confinamentoDaMontagem;
            // Repositórios com um commit (a base das worktrees) e o catálogo real deles, também para o gerenciador Git.
            ambiente.Registro = new RepositoryRegistry(Path.Combine(ambiente.raiz, "config", "repositories.json"));
            ambiente.Primeiro = ambiente.Git("first");
            ambiente.Registro.Add("@first", ambiente.Primeiro);
            ambiente.Segundo = ambiente.Git("second");
            ambiente.Registro.Add("@second", ambiente.Segundo);
            ambiente.Provider = Provider(banco.ConnectionString, configurar: services =>
            {
                services.Replace(ServiceDescriptor.Singleton<IAgentModelCatalog>(ambiente.Catalogo));
                services.Replace(ServiceDescriptor.Singleton<Dante.Application.Contextos.ICatalogoDeRepositorios>(ambiente.Registro));
                services.AddSingleton(ambiente.OpcoesDeWorktrees);
                services.Replace(ServiceDescriptor.Singleton(ambiente.confinamentoDaMontagem));
            });
            ambiente.Espelho = new EspelhoDoLedger(ambiente.Escopos, NullLogger<EspelhoDoLedger>.Instance);
            ambiente.Jobs = new JobRegistry(ambiente.Espelho);
            ambiente.Sessoes = new SessionRegistry(ambiente.Drivers, ambiente.Logs.Para<SessionRegistry>(),
                new TelegramDeliveryService(ambiente.Api, NullLogger<TelegramDeliveryService>.Instance), ledger: ambiente.Espelho,
                confinamento: ambiente.confinamentoDaExecucao);
            await Task.CompletedTask;
            return ambiente;
        }

        public async Task IniciarAsync(bool processador = true, int slots = 1)
        {
            var registro = Registro;
            var options = Options.Create(new TelegramOptions { BotToken = "test", AllowedUserIds = "123" });
            var delivery = new TelegramDeliveryService(Api, NullLogger<TelegramDeliveryService>.Instance);
            var metricas = new MetricasDaFila();
            executorDeJobs = new ExecutorDeJobsDaFila(Escopos, Jobs, Espelho, Sinal, metricas,
                NullLogger<ExecutorDeJobsDaFila>.Instance, Api, identidade);
            executorDeTarefas = new ExecutorDeTarefasDaFila(Escopos, Jobs, Espelho, Sinal,
                Logs.Para<ExecutorDeTarefasDaFila>(), Api, identidade,
                Provider.GetRequiredService<IGerenciadorDeWorktrees>(), confinamento: confinamentoDaExecucao);
            var runner = new RunnerDeTeste();
            servico = new TelegramPollingService(Api, options, new TelegramUserAuthorizer(options), runner, runner, Jobs,
                Logs.Para<TelegramPollingService>(), registro, new GeneralWorkspace(Path.Combine(raiz, "general")),
                new AssistantSettingsStore(Path.Combine(raiz, "settings.json")), Sessoes, delivery, Catalogo,
                filaDeJobs: executorDeJobs, agentes: new TelegramAgentes(Escopos), filaDeTarefas: executorDeTarefas,
                execucoes: new TelegramExecucoes(Escopos, NullLogger<TelegramExecucoes>.Instance),
                confinamento: confinamentoDaMontagem);
            await servico.StartAsync(CancellationToken.None);
            if (processador) await IniciarProcessadorAsync(slots);
        }

        public async Task IniciarProcessadorAsync(int slots = 1)
        {
            processador = new ProcessadorDaFila(Escopos, identidade, Rapidas with { Slots = slots }, Sinal, [executorDeJobs!, executorDeTarefas!],
                new MetricasDaFila(), Logs.Para<ProcessadorDaFila>(), worktrees: OpcoesDeWorktrees);
            await processador.StartAsync(CancellationToken.None);
        }

        public async Task<VersaoDoAgenteDto> VersaoAsync(string handle)
        {
            await using var escopo = Provider.CreateAsyncScope();
            return (await escopo.ServiceProvider.GetRequiredService<ICadastroDeAgentesAppService>().ResolverAsync(handle)).Versao!;
        }

        public void Enviar(string texto, long idDaMensagem) => Api.Enviar(texto, idDaMensagem);

        public async Task<string> Send(string texto, long idDaMensagem)
        {
            Api.Enviar(texto, idDaMensagem);
            return await ProximaAsync();
        }

        public Task<string> ProximaAsync() => Api.ProximaAsync();

        public async Task<FakeSessionDriver> DriverComAsync(string chamada, FakeSessionDriver? ignorar = null)
        {
            FakeSessionDriver? achado = null;
            await Eventually(() => (achado = Drivers.Created.FirstOrDefault(d => d != ignorar && d.Calls.Contains(chamada))) is not null);
            return achado!;
        }

        private string Git(string nome)
        {
            var caminho = Path.Combine(raiz, nome);
            Directory.CreateDirectory(caminho);
            using var git = Process.Start(new ProcessStartInfo("git")
            {
                WorkingDirectory = caminho, UseShellExecute = false, RedirectStandardOutput = true,
                RedirectStandardError = true, ArgumentList = { "init", "-q" }
            })!;
            git.WaitForExit();
            Assert.Equal(0, git.ExitCode);
            File.WriteAllText(Path.Combine(caminho, "README.md"), $"# {nome}\n");
            RepositorioGitDeTeste.Git(caminho, "add", "-A");
            RepositorioGitDeTeste.Git(caminho, "-c", "user.name=t", "-c", "user.email=t@t", "commit", "-q", "-m", "inicial");
            return caminho;
        }

        public async ValueTask DisposeAsync()
        {
            if (servico is not null)
            {
                await servico.StopAsync(CancellationToken.None);
                servico.Dispose();
            }
            if (processador is not null) await processador.StopAsync(CancellationToken.None);
            await Sessoes.DisposeAsync();
            await Espelho.DisposeAsync();
            foreach (var descartavel in descartaveis) await descartavel.DisposeAsync();
            await Provider.DisposeAsync();
            if (Directory.Exists(raiz)) Directory.Delete(raiz, true);
        }
    }

    internal sealed class BotDeTeste : ITelegramBotApi
    {
        private readonly Channel<TelegramUpdate> updates = Channel.CreateUnbounded<TelegramUpdate>();
        private readonly Channel<string> mensagens = Channel.CreateUnbounded<string>();
        private long proximo;

        // Chat privado: o id do chat é o do usuário (123).
        public void Enviar(string texto, long idDaMensagem) => updates.Writer.TryWrite(new TelegramUpdate(
            Interlocked.Increment(ref proximo), new TelegramMessage(new TelegramChat(123), texto, new TelegramUser(123), idDaMensagem)));

        public async Task<string> ProximaAsync() =>
            await mensagens.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(20));

        public async Task<IReadOnlyList<TelegramUpdate>> GetUpdatesAsync(long offset, CancellationToken cancellationToken) =>
            [await updates.Reader.ReadAsync(cancellationToken)];

        // #511: mensagens que o envio deixa expirar, como o timeout do HTTP (TaskCanceledException sem cancelamento pedido). Ficam
        // em Expiradas, não na fila de mensagens.
        public Func<string, bool>? ExpirarEnvio { get; set; }
        public System.Collections.Concurrent.ConcurrentQueue<string> Expiradas { get; } = new();

        public Task SendMessageAsync(long chatId, string text, CancellationToken cancellationToken)
        {
            Assert.Equal(123, chatId);
            if (ExpirarEnvio?.Invoke(text) == true)
            {
                Expiradas.Enqueue(text);
                throw new TaskCanceledException("O envio ao Telegram expirou.");
            }
            mensagens.Writer.TryWrite(text);
            return Task.CompletedTask;
        }

        public Task SendChatActionAsync(long chatId, string action, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    // Logs de teste: a mensagem formatada e a exceção, se houver, de cada registro.
    internal sealed class LogsDeTeste
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<string> registros = new();

        public IReadOnlyList<string> Registros => registros.ToArray();

        public Microsoft.Extensions.Logging.ILogger<T> Para<T>() => new Registro<T>(registros);

        private sealed class Registro<T>(System.Collections.Concurrent.ConcurrentQueue<string> registros)
            : Microsoft.Extensions.Logging.ILogger<T>
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

            public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId,
                TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
                registros.Enqueue(formatter(state, exception) + (exception is null ? "" : " " + exception));
        }
    }

    private sealed class RunnerDeTeste : ICodexRunner, IClaudeRunner
    {
        public Task<AgentProcessResult> RunAsync(string prompt, string workingDirectory,
            CancellationToken cancellationToken = default, bool generalMode = false,
            IReadOnlyDictionary<string, string>? environment = null, string? model = null, string? effort = null,
            IReadOnlyList<Dante.Application.Anexos.Attachment>? attachments = null, IReadOnlyList<string>? additionalDirectories = null) =>
            Task.FromResult(new AgentProcessResult(AgentProcessStatus.Succeeded, "done", "", 0, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));
    }
}
