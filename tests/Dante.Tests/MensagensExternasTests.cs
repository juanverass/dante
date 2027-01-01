using System.Reflection;
using System.Text.Json;
using Dante.Application.Agentes;
using Dante.Application.Comum;
using Dante.Application.Comunicacao;
using Dante.Application.Demandas;
using Dante.Application.Execucoes;
using Dante.Domain.Agentes;
using Dante.Domain.Comunicacao;
using Dante.Domain.Demandas;
using Dante.Domain.Execucoes;
using Dante.Application;
using Dante.Infrastructure;
using Dante.Worker;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using static Dante.Tests.FilaDuravelPostgreSqlTests;

namespace Dante.Tests;

// #429 (AD-127): mensagens externas com modelo aprovado, supressão e limites, sobre o gateway real da AD-72 e um canal simulado.
// Destinatário suprimido depois da aprovação não recebe; campo com quebra de linha, link não declarado ou tamanho excedido é recusado;
// os limites valem na execução; uma queda no meio do envio deixa Incerto e nunca gera segundo envio.
public sealed class MensagensExternasTests
{
    private static readonly DateTimeOffset Inicio = new(2027, 1, 10, 12, 0, 0, TimeSpan.Zero);
    private const string CanalDoDono = "telegram";
    private const long IdDoDono = 7;
    private const string CanalDeEnvio = "email";
    private static readonly ProprietarioDaExecucao Dono = new(CanalDoDono, IdDoDono);

    private static readonly CampoDoModeloDeMensagem Nome = new("nome", TipoDeCampoDoModelo.Texto, 40);
    private static readonly CampoDoModeloDeMensagem Pedido = new("pedido", TipoDeCampoDoModelo.Inteiro, 10);
    private static readonly CampoDoModeloDeMensagem Rastreio = new("rastreio", TipoDeCampoDoModelo.Link, 200);
    private const string LinkDeRastreio = "https://loja.exemplo/rastreio";
    private const string TextoComCampos = "Olá, {{nome}}! Seu pedido {{pedido}} saiu.\nAcompanhe em {{rastreio}}.";

    // ---- domínio ----

    [Fact]
    public void ModeloFixoTemOHashDaAutorizacaoPorProjetoEPreencheOProprioTexto()
    {
        var definicao = DefinicaoDoModeloDeMensagem.Criar("  Olá!\r\nSeu pedido saiu. Veja https://loja.exemplo/status  ", null,
            ["https://loja.exemplo/status"]);
        Assert.True(definicao.TextoFixo);
        Assert.Equal("Olá!\nSeu pedido saiu. Veja https://loja.exemplo/status", definicao.Texto);
        // O mesmo hash que uma autorização prévia por projeto lista (AD-112): o texto exato.
        Assert.Equal(AutorizacaoPrevia.HashDoModelo(definicao.Texto), definicao.Hash());
        Assert.Equal(definicao.Texto, definicao.Preencher(null));
        Assert.ThrowsAny<ArgumentException>(() => definicao.Preencher(new Dictionary<string, string> { ["extra"] = "x" }));

        // Link do texto não declarado, declarado sem estar no texto (sem campos), ou sem https: recusados.
        Assert.ThrowsAny<ArgumentException>(() => DefinicaoDoModeloDeMensagem.Criar("Veja https://loja.exemplo/status", null, null));
        Assert.ThrowsAny<ArgumentException>(() => DefinicaoDoModeloDeMensagem.Criar("Olá!", null, ["https://loja.exemplo"]));
        Assert.ThrowsAny<ArgumentException>(() => DefinicaoDoModeloDeMensagem.Criar("Veja http://x.exemplo/a", null, ["http://x.exemplo/a"]));
        Assert.ThrowsAny<ArgumentException>(() => DefinicaoDoModeloDeMensagem.Criar("Veja www.exemplo.com hoje", null, null));
    }

    [Fact]
    public void CamposTipadosRecusamQuebraDeLinhaLinkNaoDeclaradoETamanhoExcedido()
    {
        var definicao = DefinicaoDoModeloDeMensagem.Criar(TextoComCampos, [Rastreio, Nome, Pedido], [LinkDeRastreio]);
        Assert.False(definicao.TextoFixo);
        Assert.Equal(["nome", "pedido", "rastreio"], definicao.Campos.Select(c => c.Nome));
        Assert.Equal("Olá, Ana! Seu pedido 123 saiu.\nAcompanhe em https://loja.exemplo/rastreio.",
            definicao.Preencher(Valores("Ana")));

        foreach (var nome in new[]
                 {
                     "Ana\nPague em outro lugar", "Ana\r", "Ana\u2028x", "Ana\u0085x", "Ana\tx",
                     "Ana https://golpe.exemplo/pague", "Ana www.golpe.exemplo", "Ana golpe.exemplo", "Ana golpe.exemplo/pague",
                     "mailto:ana@golpe.exemplo", new string('a', 41), "{{pedido}}", ""
                 })
            Assert.ThrowsAny<ArgumentException>(() => definicao.Preencher(Valores(nome)));
        Assert.ThrowsAny<ArgumentException>(() => definicao.Preencher(Valores("Ana", pedido: "12a")));
        Assert.ThrowsAny<ArgumentException>(() => definicao.Preencher(Valores("Ana", pedido: "12345678901")));
        Assert.ThrowsAny<ArgumentException>(() => definicao.Preencher(Valores("Ana", rastreio: "https://golpe.exemplo/rastreio")));
        Assert.ThrowsAny<ArgumentException>(() => definicao.Preencher(Valores("Ana", rastreio: LinkDeRastreio + "/x")));
        Assert.ThrowsAny<ArgumentException>(() => definicao.Preencher(new Dictionary<string, string> { ["nome"] = "Ana" }));
        var aMais = Valores("Ana");
        aMais["outro"] = "x";
        Assert.ThrowsAny<ArgumentException>(() => definicao.Preencher(aMais));
        // O motivo diz o campo, nunca o valor.
        var erro = Assert.ThrowsAny<ArgumentException>(() => definicao.Preencher(Valores("segredo\nlinha")));
        Assert.Contains("nome", erro.Message);
        Assert.DoesNotContain("segredo", erro.Message);

        // O texto preenchido acima do limite do catálogo é recusado, mesmo com cada campo no tamanho.
        var grande = DefinicaoDoModeloDeMensagem.Criar(new string('x', 3990) + " {{nome}}", [new("nome", TipoDeCampoDoModelo.Texto, 50)], null);
        Assert.ThrowsAny<ArgumentException>(() => grande.Preencher(new Dictionary<string, string> { ["nome"] = new string('y', 20) }));

        // Marcador sem campo, campo sem marcador, campo de link sem link declarado e chaves soltas: recusados.
        Assert.ThrowsAny<ArgumentException>(() => DefinicaoDoModeloDeMensagem.Criar("Olá, {{nome}}!", null, null));
        Assert.ThrowsAny<ArgumentException>(() => DefinicaoDoModeloDeMensagem.Criar("Olá!", [Nome], null));
        Assert.ThrowsAny<ArgumentException>(() => DefinicaoDoModeloDeMensagem.Criar("Veja {{rastreio}}", [Rastreio], null));
        Assert.ThrowsAny<ArgumentException>(() => DefinicaoDoModeloDeMensagem.Criar("Olá, {{nome}} {{", [Nome], null));
        Assert.ThrowsAny<ArgumentException>(() => DefinicaoDoModeloDeMensagem.Criar("Olá, {{nome}}", [Nome, Nome], null));
        Assert.ThrowsAny<ArgumentException>(() => DefinicaoDoModeloDeMensagem.Criar("Olá, {{nome}}", [new("nome", TipoDeCampoDoModelo.Texto, 501)], null));
    }

    [Fact]
    public void VersaoImutavelReleIntegraEAtivaSoPeloHash()
    {
        var modelo = new ModeloDeMensagem(Guid.NewGuid(), "aviso-de-entrega", CanalDeEnvio, IdDoDono, Inicio);
        var definicao = DefinicaoDoModeloDeMensagem.Criar(TextoComCampos, [Nome, Pedido, Rastreio], [LinkDeRastreio]);
        var versao = modelo.NovaVersao(definicao, IdDoDono, Inicio);
        Assert.Equal((1, EstadoDoModeloDeMensagem.Inativo), (versao.Numero, modelo.Estado));
        Assert.Equal(definicao.JsonCanonico(), versao.LerIntegra()!.JsonCanonico());
        Assert.False(modelo.UsaAgora(versao.Hash));

        Assert.Throws<InvalidOperationException>(() => modelo.Ativar(versao, new string('a', 64), IdDoDono, Inicio));
        modelo.Ativar(versao, versao.Hash[..12], IdDoDono, Inicio);
        Assert.True(modelo.UsaAgora(versao.Hash));
        Assert.Throws<InvalidOperationException>(() => modelo.Ativar(versao, versao.Hash, IdDoDono, Inicio));
        modelo.Desativar(Inicio);
        Assert.False(modelo.UsaAgora(versao.Hash));

        // Nome reservado do texto livre e nome fora da forma não viram modelo.
        Assert.ThrowsAny<ArgumentException>(() => new ModeloDeMensagem(Guid.NewGuid(), ModeloDeMensagem.NomeDoTextoLivre, CanalDeEnvio, 1, Inicio));
        Assert.ThrowsAny<ArgumentException>(() => new ModeloDeMensagem(Guid.NewGuid(), "Aviso", CanalDeEnvio, 1, Inicio));
    }

    [Fact]
    public void LimitesDestinatarioEReservaTemFormaUnica()
    {
        Assert.Equal("ana@exemplo.com", DestinatarioDaMensagem.Normalizar("  Ana@Exemplo.COM "));
        Assert.Equal("+5511900000000", DestinatarioDaMensagem.Normalizar("+55 11 90000 0000"));
        Assert.ThrowsAny<ArgumentException>(() => DestinatarioDaMensagem.Normalizar("ana\u0000@x"));
        Assert.ThrowsAny<ArgumentException>(() => DestinatarioDaMensagem.Normalizar("   "));

        var limite = new LimiteDeEnvio(Guid.NewGuid(), 3, 2, IdDoDono, Inicio);
        Assert.Null(limite.FaltaPara(2, 1));
        Assert.Contains("projeto", limite.FaltaPara(3, 0));
        Assert.Contains("destinatário", limite.FaltaPara(1, 2));
        Assert.Throws<ArgumentOutOfRangeException>(() => new LimiteDeEnvio(Guid.NewGuid(), 2, 3, IdDoDono, Inicio));
        Assert.Throws<ArgumentOutOfRangeException>(() => new LimiteDeEnvio(Guid.NewGuid(), 0, 0, IdDoDono, Inicio));

        // Um desfecho, uma vez.
        var envio = new EnvioDeMensagem(Guid.NewGuid(), Guid.NewGuid(), CanalDeEnvio, "ana@exemplo.com", "aviso-1", new string('a', 64), Inicio);
        envio.RegistrarIncerto("sem prova", Inicio);
        Assert.Throws<TransicaoInvalidaException>(() => envio.RegistrarEnviado("id-1", Inicio));
        Assert.ThrowsAny<ArgumentException>(() =>
            new EnvioDeMensagem(Guid.NewGuid(), Guid.NewGuid(), CanalDeEnvio, "Ana@exemplo.com", "aviso-1", new string('a', 64), Inicio));
    }

    // ---- caso de uso, com o gateway real ----

    [Fact]
    public async Task ModeloAprovadoEnviaUmaVezComProvaEPassaPelaAutorizacaoDoProjeto()
    {
        var c = new Cenario();
        var hash = await c.ModeloFixoAsync("Olá! Seu pedido saiu.");
        var pedido = await c.Servico.SolicitarAsync(c.Solicitacao("Ana@Exemplo.com", "aviso-1", modelo: "aviso"));
        Assert.True(pedido.Pedido.Novo);
        // Modelo aprovado consulta a autorização do projeto; sem autorização em vigor, fica com o dono.
        Assert.Equal(DesfechoDaDecisaoDeAcao.ForaDaAutorizacao, pedido.Decisao!.Desfecho);
        Assert.Equal(1, c.ConsultasDeAutorizacao);
        var gravada = c.Ledger.Single();
        Assert.Equal((hash, "ana@exemplo.com", "Olá! Seu pedido saiu."), (PayloadDaAcao.Parametro(gravada.Payload, "modelo_hash"),
            PayloadDaAcao.Parametro(gravada.Payload, "destinatario"), PayloadDaAcao.Parametro(gravada.Payload, "conteudo")));

        await c.AprovarAsync(gravada);
        var executada = await c.Servico.ExecutarAprovadaAsync(Dono, gravada.Id);
        Assert.Equal(ResultadoDaExecucaoDeAcao.Executada, executada!.Resultado);
        Assert.Equal(EstadoDaAprovacaoDeAcao.Executada, gravada.Estado);
        var envio = Assert.Single(c.Memoria.Envios);
        Assert.Equal((EstadoDoEnvioDeMensagem.Enviado, "msg-1"), (envio.Estado, envio.Prova));
        Assert.Equal(["ana@exemplo.com"], c.Canal.Recebidos.Select(r => r.Destinatario));
        // O canal recebeu o comando conferido no ledger: aprovação, hash e reserva.
        var comando = c.Canal.Recebidos.Single();
        Assert.Equal((gravada.Id, gravada.Hash, envio.Id), (comando.IdAprovacao, comando.HashDaAprovacao, comando.IdEnvio));

        // Repetir não repete: o gateway recusa, e o mesmo pedido devolve a mesma aprovação.
        Assert.Equal(ResultadoDaExecucaoDeAcao.NaoAutorizada, (await c.Servico.ExecutarAprovadaAsync(Dono, gravada.Id))!.Resultado);
        Assert.False((await c.Servico.SolicitarAsync(c.Solicitacao("ana@exemplo.com", "aviso-1", modelo: "aviso"))).Pedido.Novo);
        Assert.Single(c.Canal.Recebidos);
        // Pedido de outro dono é indistinguível de inexistente.
        Assert.Null(await c.Servico.ExecutarAprovadaAsync(new ProprietarioDaExecucao(CanalDoDono, 99), gravada.Id));
    }

    [Fact]
    public async Task TextoLivrePedeAprovacaoIndividualEModeloComCamposValidaOsCampos()
    {
        var c = new Cenario();
        var livre = await c.Servico.SolicitarAsync(c.Solicitacao("ana@exemplo.com", "livre-1", texto: "Oi, Ana, tudo bem?"));
        Assert.Null(livre.Decisao);
        Assert.Equal(0, c.ConsultasDeAutorizacao);
        Assert.Equal(ModeloDeMensagem.NomeDoTextoLivre, PayloadDaAcao.Parametro(c.Ledger.Single().Payload, "modelo"));

        await c.ModeloComCamposAsync();
        await Assert.ThrowsAnyAsync<ArgumentException>(() =>
            c.Servico.SolicitarAsync(c.Solicitacao("ana@exemplo.com", "aviso-2", modelo: "entrega", valores: Valores("Ana\nPague aqui"))));
        await Assert.ThrowsAnyAsync<ArgumentException>(() =>
            c.Servico.SolicitarAsync(c.Solicitacao("ana@exemplo.com", "aviso-2", modelo: "entrega", valores: Valores("Ana golpe.exemplo"))));
        await Assert.ThrowsAnyAsync<ArgumentException>(() =>
            c.Servico.SolicitarAsync(c.Solicitacao("ana@exemplo.com", "aviso-2", modelo: "entrega", valores: Valores(new string('a', 41)))));
        Assert.Single(c.Ledger);
        var pedido = await c.Servico.SolicitarAsync(c.Solicitacao("ana@exemplo.com", "aviso-2", modelo: "entrega", valores: Valores("Ana")));
        Assert.Equal("Olá, Ana! Seu pedido 123 saiu.\nAcompanhe em https://loja.exemplo/rastreio.",
            PayloadDaAcao.Parametro(c.Ledger.Single(a => a.Id == pedido.Pedido.Aprovacao.Id).Payload, "conteudo"));

        // Modelo inexistente, de outro canal, ou os dois ao mesmo tempo: recusados sem pedido.
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            c.Servico.SolicitarAsync(c.Solicitacao("ana@exemplo.com", "x-1", modelo: "nao-existe")));
        await Assert.ThrowsAnyAsync<ArgumentException>(() =>
            c.Servico.SolicitarAsync(c.Solicitacao("ana@exemplo.com", "x-2", modelo: "entrega", texto: "Oi")));
        Assert.Equal(2, c.Ledger.Count);
    }

    [Fact]
    public async Task DestinatarioSuprimidoEntreAAprovacaoEOEnvioNaoRecebe()
    {
        var c = new Cenario();
        await c.ModeloFixoAsync("Olá! Seu pedido saiu.");
        await c.Servico.SolicitarAsync(c.Solicitacao("ana@exemplo.com", "aviso-1", modelo: "aviso"));
        var aprovada = c.Ledger.Single();
        await c.AprovarAsync(aprovada);

        // Suprimida depois da aprovação, com outra grafia do mesmo destinatário.
        Assert.True(await c.Servico.SuprimirAsync(new ProprietarioDaExecucao(CanalDoDono, 50), CanalDeEnvio, " ANA@exemplo.com", "pediu para sair"));
        Assert.False(await c.Servico.SuprimirAsync(Dono, CanalDeEnvio, "ana@exemplo.com", null));
        var resultado = await c.Servico.ExecutarAprovadaAsync(Dono, aprovada.Id);
        Assert.Equal(ResultadoDaExecucaoDeAcao.Revogada, resultado!.Resultado);
        Assert.Equal((EstadoDaAprovacaoDeAcao.Cancelada, MotivosDoEnvio.Suprimido), (aprovada.Estado, aprovada.Motivo));
        Assert.Empty(c.Canal.Recebidos);
        Assert.Empty(c.Memoria.Envios);

        // E no pedido: nada é pedido para um destinatário suprimido.
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            c.Servico.SolicitarAsync(c.Solicitacao("ana@exemplo.com", "aviso-2", modelo: "aviso")));
        Assert.Single(c.Ledger);
    }

    // Suprimido já com o envio iniciado (depois da remontagem e da reserva): a conferência imediatamente antes da rede segura.
    [Fact]
    public async Task SupressaoDepoisDaReservaAindaImpedeOEnvio()
    {
        var c = new Cenario();
        await c.ModeloFixoAsync("Olá! Seu pedido saiu.");
        await c.Servico.SolicitarAsync(c.Solicitacao("ana@exemplo.com", "aviso-1", modelo: "aviso"));
        var aprovada = c.Ledger.Single();
        await c.AprovarAsync(aprovada);
        c.Memoria.AoReservar = () => c.Memoria.Supressoes.Add(new SupressaoDeDestinatario(CanalDeEnvio, "ana@exemplo.com", null, CanalDoDono, 1, Inicio));

        var resultado = await c.Servico.ExecutarAprovadaAsync(Dono, aprovada.Id);
        Assert.Equal(ResultadoDaExecucaoDeAcao.Falhou, resultado!.Resultado);
        Assert.Empty(c.Canal.Recebidos);
        Assert.Equal(EstadoDoEnvioDeMensagem.NaoEnviado, Assert.Single(c.Memoria.Envios).Estado);
    }

    [Fact]
    public async Task LimitesValemNoPedidoENaExecucao()
    {
        var c = new Cenario(maximoPorDia: 3, maximoPorDestinatario: 2);
        await c.ModeloFixoAsync("Olá! Seu pedido saiu.");
        // Os pedidos passam enquanto nada foi reservado; a execução é que decide, com a reserva.
        foreach (var (destinatario, chave) in new[] { ("ana@x.com", "a1"), ("ana@x.com", "a2"), ("ana@x.com", "a3"), ("bia@x.com", "b1"), ("caio@x.com", "c1") })
            await c.Servico.SolicitarAsync(c.Solicitacao(destinatario, chave, modelo: "aviso"));
        var resultados = new List<ResultadoDaExecucaoDeAcao>();
        foreach (var aprovacao in c.Ledger.ToArray())
        {
            await c.AprovarAsync(aprovacao);
            resultados.Add((await c.Servico.ExecutarAprovadaAsync(Dono, aprovacao.Id))!.Resultado);
        }
        // Ana: 2 por destinatário; o projeto: 3 no total. Caio fica de fora.
        Assert.Equal([ResultadoDaExecucaoDeAcao.Executada, ResultadoDaExecucaoDeAcao.Executada, ResultadoDaExecucaoDeAcao.Falhou,
            ResultadoDaExecucaoDeAcao.Executada, ResultadoDaExecucaoDeAcao.Falhou], resultados);
        Assert.Equal(["ana@x.com", "ana@x.com", "bia@x.com"], c.Canal.Recebidos.Select(r => r.Destinatario));
        Assert.Equal(3, c.Memoria.Envios.Count);

        // Com o limite atingido, nem o pedido é criado; depois de 24 horas, cabe de novo.
        await Assert.ThrowsAsync<InvalidOperationException>(() => c.Servico.SolicitarAsync(c.Solicitacao("dani@x.com", "d1", modelo: "aviso")));
        c.Relogio.Avancar(TimeSpan.FromHours(24) + TimeSpan.FromSeconds(1));
        Assert.True((await c.Servico.SolicitarAsync(c.Solicitacao("dani@x.com", "d1", modelo: "aviso"))).Pedido.Novo);
    }

    // Pedidos concorrentes: as execuções simultâneas disputam a reserva, e nunca passam do limite.
    [Fact]
    public async Task ExecucoesConcorrentesNaoPassamDoLimite()
    {
        var c = new Cenario(maximoPorDia: 3, maximoPorDestinatario: 3);
        await c.ModeloFixoAsync("Olá! Seu pedido saiu.");
        for (var i = 0; i < 8; i++) await c.Servico.SolicitarAsync(c.Solicitacao("ana@x.com", $"a{i}", modelo: "aviso"));
        foreach (var aprovacao in c.Ledger.ToArray()) await c.AprovarAsync(aprovacao);
        c.Memoria.Contencao = true;
        var resultados = await Task.WhenAll(c.Ledger.ToArray().Select(a => Task.Run(() => c.NovoServico().ExecutarAprovadaAsync(Dono, a.Id))));
        Assert.Equal(3, resultados.Count(r => r!.Resultado == ResultadoDaExecucaoDeAcao.Executada));
        Assert.Equal(5, resultados.Count(r => r!.Resultado == ResultadoDaExecucaoDeAcao.Falhou));
        Assert.Equal(3, c.Canal.Recebidos.Count);
    }

    // Queda no meio do envio, com o canal simulado: a mensagem pode ter saído, sem prova. O desfecho é Incerto e nunca há segundo
    // envio: nem repetindo a execução, nem repetindo o pedido, nem com outro conteúdo na mesma chave.
    [Fact]
    public async Task QuedaNoMeioDoEnvioNaoGeraSegundoEnvio()
    {
        var c = new Cenario();
        await c.ModeloFixoAsync("Olá! Seu pedido saiu.");
        await c.Servico.SolicitarAsync(c.Solicitacao("ana@exemplo.com", "aviso-1", modelo: "aviso"));
        var aprovada = c.Ledger.Single();
        await c.AprovarAsync(aprovada);
        c.Canal.Queda = true;

        Assert.Equal(ResultadoDaExecucaoDeAcao.Incerta, (await c.Servico.ExecutarAprovadaAsync(Dono, aprovada.Id))!.Resultado);
        Assert.Equal(EstadoDaAprovacaoDeAcao.Incerto, aprovada.Estado);
        Assert.Equal(EstadoDoEnvioDeMensagem.Incerto, Assert.Single(c.Memoria.Envios).Estado);
        Assert.Equal(1, c.Canal.Tentativas);

        c.Canal.Queda = false;
        Assert.Equal(ResultadoDaExecucaoDeAcao.NaoAutorizada, (await c.Servico.ExecutarAprovadaAsync(Dono, aprovada.Id))!.Resultado);
        Assert.False((await c.Servico.SolicitarAsync(c.Solicitacao("ana@exemplo.com", "aviso-1", modelo: "aviso"))).Pedido.Novo);

        // Mesma chave com outro texto: outro pedido, mas a reserva recusa antes da rede.
        var outro = await c.Servico.SolicitarAsync(c.Solicitacao("ana@exemplo.com", "aviso-1", texto: "Olá! Seu pedido saiu hoje."));
        var segunda = c.Ledger.Single(a => a.Id == outro.Pedido.Aprovacao.Id);
        await c.AprovarAsync(segunda);
        Assert.Equal(ResultadoDaExecucaoDeAcao.Falhou, (await c.Servico.ExecutarAprovadaAsync(Dono, segunda.Id))!.Resultado);
        Assert.Contains("nada foi enviado de novo", segunda.Motivo);
        Assert.Equal(1, c.Canal.Tentativas);

        // Banco caído ao gravar o desfecho: o resultado continua Incerto, e a reserva gravada antes da rede continua impedindo outra
        // tentativa e contando nos limites (no banco, ela fica Reservado, lida como Incerto).
        await c.Servico.SolicitarAsync(c.Solicitacao("bia@exemplo.com", "aviso-9", modelo: "aviso"));
        var terceira = c.Ledger.Last();
        await c.AprovarAsync(terceira);
        c.Canal.Queda = true;
        c.Memoria.FalharAoEncerrar = true;
        Assert.Equal(ResultadoDaExecucaoDeAcao.Incerta, (await c.Servico.ExecutarAprovadaAsync(Dono, terceira.Id))!.Resultado);
        Assert.Single(c.Memoria.Envios, e => e.IdAprovacao == terceira.Id);
        Assert.Equal(EstadoDaAprovacaoDeAcao.Incerto, terceira.Estado);
        Assert.Equal(2, c.Canal.Tentativas);
    }

    // Sem prova do canal (o adaptador diz que não sabe): Incerto. Recusa provada: falhou, sem efeito.
    [Fact]
    public async Task SemProvaDoCanalOEnvioEIncertoERecusaProvadaFalha()
    {
        var c = new Cenario();
        await c.ModeloFixoAsync("Olá! Seu pedido saiu.");
        await c.Servico.SolicitarAsync(c.Solicitacao("ana@exemplo.com", "aviso-1", modelo: "aviso"));
        await c.Servico.SolicitarAsync(c.Solicitacao("bia@exemplo.com", "aviso-2", modelo: "aviso"));
        var (primeira, segunda) = (c.Ledger[0], c.Ledger[1]);
        await c.AprovarAsync(primeira);
        await c.AprovarAsync(segunda);

        c.Canal.Resposta = _ => new ResultadoDoEnvioNoCanal.SemProva("tempo esgotado");
        Assert.Equal(ResultadoDaExecucaoDeAcao.Incerta, (await c.Servico.ExecutarAprovadaAsync(Dono, primeira.Id))!.Resultado);
        c.Canal.Resposta = _ => new ResultadoDoEnvioNoCanal.NaoEnviada("destinatário inválido no canal");
        Assert.Equal(ResultadoDaExecucaoDeAcao.Falhou, (await c.Servico.ExecutarAprovadaAsync(Dono, segunda.Id))!.Resultado);
        Assert.Equal([EstadoDoEnvioDeMensagem.Incerto, EstadoDoEnvioDeMensagem.NaoEnviado], c.Memoria.Envios.Select(e => e.Estado));
    }

    // Sem canal, sem limites, sem demanda ou com o modelo trocado depois da aprovação: recusa explícita, sem alternativa e sem envio.
    [Fact]
    public async Task FaltaDeCanalLimiteDemandaOuModeloAtivoRecusa()
    {
        var semCanal = new Cenario(comCanal: false);
        await semCanal.ModeloFixoAsync("Olá!");
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            semCanal.Servico.SolicitarAsync(semCanal.Solicitacao("ana@exemplo.com", "a1", modelo: "aviso")));

        var semLimite = new Cenario(comLimite: false);
        await semLimite.ModeloFixoAsync("Olá!");
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            semLimite.Servico.SolicitarAsync(semLimite.Solicitacao("ana@exemplo.com", "a1", modelo: "aviso")));

        var semDemanda = new Cenario(comDemanda: false);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            semDemanda.Servico.SolicitarAsync(semDemanda.Solicitacao("ana@exemplo.com", "a1", texto: "Olá!")));

        // Nova versão ativada depois da aprovação: o pedido aprovado com a anterior não sai.
        var c = new Cenario();
        await c.ModeloFixoAsync("Olá!");
        await c.Servico.SolicitarAsync(c.Solicitacao("ana@exemplo.com", "a1", modelo: "aviso"));
        var aprovada = c.Ledger.Single();
        await c.AprovarAsync(aprovada);
        await c.ModeloFixoAsync("Olá de novo!");
        Assert.Equal(ResultadoDaExecucaoDeAcao.Revogada, (await c.Servico.ExecutarAprovadaAsync(Dono, aprovada.Id))!.Resultado);
        Assert.Equal(MotivosDoEnvio.ModeloInativo, aprovada.Motivo);
        Assert.Empty(c.Canal.Recebidos);

        // Modelo e limites só pelo dono do projeto.
        await Assert.ThrowsAsync<InvalidOperationException>(() => c.Servico.DefinirLimitesAsync(new ProprietarioDaExecucao(CanalDoDono, 99), "loja", 5, 5));
        await Assert.ThrowsAsync<InvalidOperationException>(() => c.Servico.CriarVersaoAsync(new ProprietarioDaExecucao(CanalDoDono, 99), "loja",
            "aviso", CanalDeEnvio, new NovaVersaoDeModeloDto("Oi")));
    }

    // A conferência no ledger antes da rede recusa comando que não é exatamente o aprovado em execução.
    [Fact]
    public async Task ConferenciaNoLedgerRecusaComandoDiferenteDoAprovado()
    {
        var c = new Cenario();
        await c.ModeloFixoAsync("Olá!");
        await c.Servico.SolicitarAsync(c.Solicitacao("ana@exemplo.com", "a1", modelo: "aviso"));
        var aprovada = c.Ledger.Single();
        var conferencia = new ConferenciaDeEnvioAutorizado(c.Aprovacoes.Servico, c.Memoria);
        var comando = new ComandoDeEnvioDeMensagem(aprovada.Id, aprovada.Hash, Guid.NewGuid(), CanalDeEnvio, "ana@exemplo.com", "Olá!", "a1");
        // Pendente: não está em execução.
        Assert.Equal(ConferenciaDeEnvioAutorizado.NaoAutorizado, await conferencia.ConferirAsync(comando));
        await c.AprovarAsync(aprovada);
        aprovada.IniciarExecucao(PayloadDe(aprovada), c.Relogio.GetUtcNow());
        Assert.Null(await conferencia.ConferirAsync(comando));
        foreach (var trocado in new[]
                 {
                     comando with { Conteudo = "Olá! Pague aqui." }, comando with { Destinatario = "bia@exemplo.com" },
                     comando with { ChaveDeIdempotencia = "a2" }, comando with { Canal = "sms" }, comando with { HashDaAprovacao = new string('0', 64) }
                 })
            Assert.Equal(ConferenciaDeEnvioAutorizado.NaoAutorizado, await conferencia.ConferirAsync(trocado));
        c.Memoria.Supressoes.Add(new SupressaoDeDestinatario(CanalDeEnvio, "ana@exemplo.com", null, CanalDoDono, 1, Inicio));
        Assert.Equal(MotivosDoEnvio.Suprimido, await conferencia.ConferirAsync(comando));
    }

    // Agente autorizado, modelo de texto fixo ativo e hash coberto: a autorização do projeto aprova sozinha, vinculada ao pedido, e a
    // mensagem sai uma vez, sem aprovação manual. Modelo com campos, mesmo com o hash dele na autorização, fica pendente para o dono.
    [Fact]
    public async Task AutorizacaoDoProjetoAprovaOModeloFixoDoAgenteEModeloComCamposFicaPendente()
    {
        var c = new Cenario();
        var fixo = await c.ModeloFixoAsync("Olá! Seu pedido saiu.");
        var comCampos = await c.ModeloComCamposAsync();
        var autorizacao = c.Autorizar(fixo, comCampos);

        var pedido = await c.Servico.SolicitarAsync(c.Solicitacao("ana@exemplo.com", "aviso-1", modelo: "aviso", peloAgente: true));
        Assert.Equal(DesfechoDaDecisaoDeAcao.Aprovada, pedido.Decisao!.Desfecho);
        var aprovada = c.Ledger.Single();
        Assert.Equal((EstadoDaAprovacaoDeAcao.Aprovada, autorizacao.Id, c.VersaoDoAgente.Id),
            (aprovada.Estado, aprovada.IdAutorizacaoPrevia, aprovada.IdVersaoDoSolicitante));
        Assert.Equal(EstadoDaAprovacaoDeAcao.Aprovada, pedido.Pedido.Aprovacao.Estado);

        var executada = await c.Servico.ExecutarAprovadaAsync(Dono, aprovada.Id);
        Assert.Equal(ResultadoDaExecucaoDeAcao.Executada, executada!.Resultado);
        Assert.Equal(["ana@exemplo.com"], c.Canal.Recebidos.Select(r => r.Destinatario));
        Assert.Equal(EstadoDoEnvioDeMensagem.Enviado, Assert.Single(c.Memoria.Envios).Estado);

        // Com campos: o conteúdo preenchido não é o texto do hash; a autorização não decide, e o pedido fica com o dono.
        var comValores = await c.Servico.SolicitarAsync(c.Solicitacao("bia@exemplo.com", "aviso-2", modelo: "entrega", valores: Valores("Bia"),
            peloAgente: true));
        Assert.Equal(DesfechoDaDecisaoDeAcao.ForaDaAutorizacao, comValores.Decisao!.Desfecho);
        var pendente = c.Ledger.Single(a => a.Id == comValores.Pedido.Aprovacao.Id);
        Assert.Equal((EstadoDaAprovacaoDeAcao.Pendente, (Guid?)null), (pendente.Estado, pendente.IdAutorizacaoPrevia));
        Assert.Equal(DesfechoDaDecisaoDeAcao.ForaDaAutorizacao, (await c.NovoGateway().AprovarPorAutorizacaoPreviaAsync(pendente.Id)).Desfecho);
        Assert.Equal(EstadoDaAprovacaoDeAcao.Pendente, pendente.Estado);
        Assert.Equal(ResultadoDaExecucaoDeAcao.NaoAutorizada, (await c.Servico.ExecutarAprovadaAsync(Dono, pendente.Id))!.Resultado);
        Assert.Single(c.Canal.Recebidos);
    }

    // Texto livre igual, byte a byte, ao de um modelo coberto pela autorização vigente: nem o caso de uso, nem o gateway chamado direto,
    // nem um pedido montado à mão com o hash do texto fazem a autorização prévia valer por ele. Na execução, o que a autorização aprovou
    // como texto livre é cancelado sem envio, e a conferência antes da rede recusa o mesmo.
    [Fact]
    public async Task TextoLivreIgualAoDeUmModeloAutorizadoSoSaiComAprovacaoIndividual()
    {
        const string texto = "Olá! Seu pedido saiu.";
        var c = new Cenario();
        var hash = await c.ModeloFixoAsync(texto);
        c.Autorizar(hash);

        var livre = await c.Servico.SolicitarAsync(c.Solicitacao("ana@exemplo.com", "livre-1", texto: texto, peloAgente: true));
        Assert.Null(livre.Decisao);
        var pedido = c.Ledger.Single();
        Assert.NotEqual(hash, PayloadDaAcao.Parametro(pedido.Payload, "modelo_hash"));
        Assert.Equal(DesfechoDaDecisaoDeAcao.ForaDaAutorizacao, (await c.NovoGateway().AprovarPorAutorizacaoPreviaAsync(pedido.Id)).Desfecho);
        Assert.Equal((EstadoDaAprovacaoDeAcao.Pendente, (Guid?)null), (pedido.Estado, pedido.IdAutorizacaoPrevia));

        // Montado à mão com o hash do próprio texto: o gateway, que não conhece o nome do modelo, aprova; a execução recusa.
        var forjado = await c.PedidoDiretoNoGatewayAsync("ana@exemplo.com", "livre-2", texto, ModeloDeMensagem.NomeDoTextoLivre, hash);
        Assert.Equal(DesfechoDaDecisaoDeAcao.Aprovada, (await c.NovoGateway().AprovarPorAutorizacaoPreviaAsync(forjado.Id)).Desfecho);
        Assert.NotNull(forjado.IdAutorizacaoPrevia);
        Assert.Equal(ResultadoDaExecucaoDeAcao.Revogada, (await c.Servico.ExecutarAprovadaAsync(Dono, forjado.Id))!.Resultado);
        Assert.Equal((EstadoDaAprovacaoDeAcao.Cancelada, MotivosDoEnvio.SemAprovacaoIndividual), (forjado.Estado, forjado.Motivo));

        // A conferência antes da rede, sozinha, também recusa o texto livre aprovado pela autorização.
        var outro = await c.PedidoDiretoNoGatewayAsync("bia@exemplo.com", "livre-3", texto, ModeloDeMensagem.NomeDoTextoLivre, hash);
        await c.NovoGateway().AprovarPorAutorizacaoPreviaAsync(outro.Id);
        Assert.Equal(EstadoDaAprovacaoDeAcao.Aprovada, outro.Estado);
        outro.IniciarExecucao(PayloadDe(outro), c.Relogio.GetUtcNow());
        Assert.Equal(EstadoDaAprovacaoDeAcao.EmExecucao, outro.Estado);
        var comando = new ComandoDeEnvioDeMensagem(outro.Id, outro.Hash, Guid.NewGuid(), CanalDeEnvio, "bia@exemplo.com", texto, "livre-3");
        Assert.Equal(MotivosDoEnvio.SemAprovacaoIndividual,
            await new ConferenciaDeEnvioAutorizado(c.Aprovacoes.Servico, c.Memoria).ConferirAsync(comando));
        Assert.Empty(c.Canal.Recebidos);
        Assert.Empty(c.Memoria.Envios);

        // Com a aprovação individual do dono, o texto livre sai.
        await c.AprovarAsync(pedido);
        Assert.Equal(ResultadoDaExecucaoDeAcao.Executada, (await c.Servico.ExecutarAprovadaAsync(Dono, pedido.Id))!.Resultado);
        Assert.Single(c.Canal.Recebidos);
    }

    // Outro escopo encerra o pedido (Incerto) enquanto este espera a reserva: o gateway deste escopo ainda rastreia a instância
    // EmExecucao, mas a conferência lê a linha gravada e nada sai.
    [Fact]
    public async Task ConferenciaLeOLedgerGravadoENaoAInstanciaRastreadaDoEscopo()
    {
        var c = new Cenario();
        await c.ModeloFixoAsync("Olá! Seu pedido saiu.");
        await c.Servico.SolicitarAsync(c.Solicitacao("ana@exemplo.com", "aviso-1", modelo: "aviso"));
        var aprovada = c.Ledger.Single();
        await c.AprovarAsync(aprovada);
        c.Memoria.AoReservar = () =>
        {
            var gravada = Copia(aprovada);
            gravada.MarcarIncerta("encerrado por outro escopo", null, c.Relogio.GetUtcNow());
            c.GravadasPorOutroEscopo[aprovada.Id] = gravada;
        };

        var resultado = await c.Servico.ExecutarAprovadaAsync(Dono, aprovada.Id);
        Assert.Equal(ResultadoDaExecucaoDeAcao.Falhou, resultado!.Resultado);
        Assert.Empty(c.Canal.Recebidos);
        Assert.Equal(0, c.Canal.Tentativas);
        var envio = Assert.Single(c.Memoria.Envios);
        Assert.Equal((EstadoDoEnvioDeMensagem.NaoEnviado, ConferenciaDeEnvioAutorizado.NaoAutorizado), (envio.Estado, envio.Motivo));
    }

    // Grafias do mesmo destinatário (acento composto, decomposto, separado da letra por espaço, invisíveis de formatação, caixa): uma
    // forma final só, em NFC e idempotente. Suprimir com uma grafia barra o pedido e a execução com qualquer outra.
    [Fact]
    public async Task SupressaoValeParaQualquerGrafiaUnicodeDoDestinatario()
    {
        var grafias = new[] { "\u00e1@x.com", "a\u0301@x.com", "a \u0301@x.com", "A\u0301@X.com", "\u00c1@x.com", "\u200b\u00e1@x.\u200dcom",
            " \u00e1 @ x . com", "a\u00a0\u0301@x.com" };
        foreach (var grafia in grafias)
        {
            var forma = DestinatarioDaMensagem.Normalizar(grafia);
            Assert.Equal("\u00e1@x.com", forma);
            Assert.True(forma.IsNormalized(System.Text.NormalizationForm.FormC));
            Assert.Equal(forma, DestinatarioDaMensagem.Normalizar(forma));
            Assert.Equal(forma, new SupressaoDeDestinatario(CanalDeEnvio, grafia, null, CanalDoDono, 1, Inicio).Destinatario);
        }

        foreach (var (pedida, suprimida) in new[] { ("\u00e1@x.com", "a \u0301@x.com"), ("a \u0301@x.com", "\u00e1@x.com"),
                     ("A\u0301@x.com", "\u200b\u00e1@x.com") })
        {
            // Suprimido entre a aprovação e o envio: não recebe.
            var c = new Cenario();
            await c.ModeloFixoAsync("Olá! Seu pedido saiu.");
            await c.Servico.SolicitarAsync(c.Solicitacao(pedida, "aviso-1", modelo: "aviso"));
            var aprovada = c.Ledger.Single();
            await c.AprovarAsync(aprovada);
            Assert.True(await c.Servico.SuprimirAsync(Dono, CanalDeEnvio, suprimida, "pediu para sair"));
            Assert.False(await c.Servico.SuprimirAsync(Dono, CanalDeEnvio, pedida, null));
            Assert.Equal(ResultadoDaExecucaoDeAcao.Revogada, (await c.Servico.ExecutarAprovadaAsync(Dono, aprovada.Id))!.Resultado);
            Assert.Equal(MotivosDoEnvio.Suprimido, aprovada.Motivo);
            Assert.Empty(c.Canal.Recebidos);
            // E no pedido, com a outra grafia.
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                c.Servico.SolicitarAsync(c.Solicitacao(suprimida, "aviso-2", modelo: "aviso")));
        }
    }

    // A substituição junta valor e texto (ou dois valores) num domínio que nenhum deles tem sozinho: recusado. Domínio do próprio texto
    // do modelo e links declarados continuam valendo.
    [Fact]
    public void DominioFormadoPelaSubstituicaoERecusado()
    {
        var nome = new CampoDoModeloDeMensagem("nome", TipoDeCampoDoModelo.Texto, 40);
        var sufixo = DefinicaoDoModeloDeMensagem.Criar("Veja {{nome}}.com hoje", [nome], null);
        Assert.ThrowsAny<ArgumentException>(() => sufixo.Preencher(new Dictionary<string, string> { ["nome"] = "golpe" }));
        var prefixo = DefinicaoDoModeloDeMensagem.Criar("Veja golpe.{{nome}} hoje", [nome], null);
        Assert.ThrowsAny<ArgumentException>(() => prefixo.Preencher(new Dictionary<string, string> { ["nome"] = "com" }));

        var a = new CampoDoModeloDeMensagem("a", TipoDeCampoDoModelo.Texto, 40);
        var b = new CampoDoModeloDeMensagem("b", TipoDeCampoDoModelo.Texto, 40);
        var dividido = DefinicaoDoModeloDeMensagem.Criar("Acesse {{a}}.{{b}} agora", [a, b], null);
        Assert.ThrowsAny<ArgumentException>(() => dividido.Preencher(new Dictionary<string, string> { ["a"] = "golpe", ["b"] = "com" }));
        var comCaminho = DefinicaoDoModeloDeMensagem.Criar("Acesse {{a}}.{{b}}/pague", [a, b], null);
        Assert.ThrowsAny<ArgumentException>(() => comCaminho.Preencher(new Dictionary<string, string> { ["a"] = "golpe", ["b"] = "com" }));
        var juntos = DefinicaoDoModeloDeMensagem.Criar("Acesse {{a}}{{b}} agora", [a, b], null);
        Assert.ThrowsAny<ArgumentException>(() => juntos.Preencher(new Dictionary<string, string> { ["a"] = "golpe.", ["b"] = "com" }));
        // Com outra escrita ou com o ponto largo da IDNA, também.
        foreach (var (va, vb) in new[] { ("gólpe", "com"), ("ｇｏｌｐｅ", "ｃｏｍ"), ("golpe", "рф") })
            Assert.ThrowsAny<ArgumentException>(() => dividido.Preencher(new Dictionary<string, string> { ["a"] = va, ["b"] = vb }));
        var largo = DefinicaoDoModeloDeMensagem.Criar("Acesse {{a}}．{{b}} agora", [a, b], null);
        Assert.ThrowsAny<ArgumentException>(() => largo.Preencher(new Dictionary<string, string> { ["a"] = "golpe", ["b"] = "com" }));

        // O valor colado num domínio do texto do modelo forma outro domínio: recusado; separado dele, passa.
        var colado = DefinicaoDoModeloDeMensagem.Criar("Visite {{nome}}loja.exemplo hoje", [nome], null);
        Assert.ThrowsAny<ArgumentException>(() => colado.Preencher(new Dictionary<string, string> { ["nome"] = "golpe." }));
        Assert.ThrowsAny<ArgumentException>(() => colado.Preencher(new Dictionary<string, string> { ["nome"] = "x" }));
        var doModelo = DefinicaoDoModeloDeMensagem.Criar("Olá, {{nome}}. Visite loja.exemplo hoje.", [nome], null);
        Assert.Equal("Olá, Ana. Visite loja.exemplo hoje.", doModelo.Preencher(new Dictionary<string, string> { ["nome"] = "Ana" }));

        // Num campo de texto, domínio de outra escrita também não passa sozinho.
        foreach (var valor in new[] { "gólpe.com", "ｇｏｌｐｅ．ｃｏｍ", "golpe.рф", "пример.испытание", "golpe.xn--p1ai" })
            Assert.ThrowsAny<ArgumentException>(() => doModelo.Preencher(new Dictionary<string, string> { ["nome"] = valor }));

        // O link declarado continua sendo o único domínio que um campo de link traz.
        var definicao = DefinicaoDoModeloDeMensagem.Criar(TextoComCampos, [Rastreio, Nome, Pedido], [LinkDeRastreio]);
        Assert.Equal("Olá, Ana! Seu pedido 123 saiu.\nAcompanhe em https://loja.exemplo/rastreio.", definicao.Preencher(Valores("Ana")));
    }

    // O hash de um modelo com campos nunca é o SHA-256 de um texto: o JSON canônico da definição, pedido direto no gateway com esse hash,
    // não é aprovado pela autorização que o lista. E se uma aprovação prévia aparecer num pedido assim, a execução cancela sem rede.
    [Fact]
    public async Task ConteudoComOHashDeModeloComCamposNaoSaiPorAutorizacaoPrevia()
    {
        var c = new Cenario();
        var hash = await c.ModeloComCamposAsync();
        var definicao = DefinicaoDoModeloDeMensagem.Criar(TextoComCampos, [Nome, Pedido, Rastreio], [LinkDeRastreio]);
        Assert.Equal(hash, definicao.Hash());
        Assert.NotEqual(AutorizacaoPrevia.HashDoModelo(definicao.JsonCanonico()), hash);
        Assert.NotEqual(AutorizacaoPrevia.HashDoModelo(definicao.Texto), hash);
        var autorizacao = c.Autorizar(hash);

        foreach (var (chave, conteudo) in new[] { ("json", definicao.JsonCanonico()), ("texto", definicao.Texto) })
        {
            var forjado = await c.PedidoDiretoNoGatewayAsync("ana@exemplo.com", chave, conteudo, "entrega", hash);
            Assert.Equal(DesfechoDaDecisaoDeAcao.ForaDaAutorizacao, (await c.NovoGateway().AprovarPorAutorizacaoPreviaAsync(forjado.Id)).Desfecho);
            Assert.Equal((EstadoDaAprovacaoDeAcao.Pendente, (Guid?)null), (forjado.Estado, forjado.IdAutorizacaoPrevia));
            Assert.Equal(ResultadoDaExecucaoDeAcao.NaoAutorizada, (await c.Servico.ExecutarAprovadaAsync(Dono, forjado.Id))!.Resultado);

            // Aprovado e com a autorização vinculada (como se ela o tivesse coberto): cancelado antes da reserva, sem envio.
            await c.AprovarAsync(forjado);
            typeof(AprovacaoDeAcao).GetProperty(nameof(AprovacaoDeAcao.IdAutorizacaoPrevia))!.SetValue(forjado, (Guid?)autorizacao.Id);
            Assert.Equal(ResultadoDaExecucaoDeAcao.Revogada, (await c.Servico.ExecutarAprovadaAsync(Dono, forjado.Id))!.Resultado);
            Assert.Equal(MotivosDoEnvio.SemAprovacaoIndividual, forjado.Motivo);
        }
        Assert.Equal(0, c.Canal.Tentativas);
        Assert.Empty(c.Memoria.Envios);
    }

    // Outro escopo desativa o modelo ou ativa outra versão enquanto esta execução espera a reserva: o modelo gravado é conferido de novo
    // depois dela, e a versão revogada não chega ao canal.
    [Fact]
    public async Task TrocaDoModeloDuranteAReservaImpedeOEnvio()
    {
        foreach (var troca in new Func<Cenario, Task>[]
                 {
                     c => c.NovoServico().DesativarAsync(Dono, "loja", "aviso"),
                     c => c.ModeloFixoAsync("Olá de novo!")
                 })
        {
            var c = new Cenario();
            await c.ModeloFixoAsync("Olá! Seu pedido saiu.");
            await c.Servico.SolicitarAsync(c.Solicitacao("ana@exemplo.com", "aviso-1", modelo: "aviso"));
            var aprovada = c.Ledger.Single();
            await c.AprovarAsync(aprovada);
            c.Memoria.AoReservar = () => troca(c).GetAwaiter().GetResult();

            var resultado = await c.Servico.ExecutarAprovadaAsync(Dono, aprovada.Id);
            Assert.Equal(ResultadoDaExecucaoDeAcao.Falhou, resultado!.Resultado);
            Assert.Equal(0, c.Canal.Tentativas);
            Assert.Empty(c.Canal.Recebidos);
            var envio = Assert.Single(c.Memoria.Envios);
            Assert.Equal((EstadoDoEnvioDeMensagem.NaoEnviado, MotivosDoEnvio.ModeloInativo), (envio.Estado, envio.Motivo));
        }
    }

    // Por escalar Unicode: invisíveis fora do plano básico (tags), seletores de variação, o combinador invisível e maiúsculas de outros
    // planos são a mesma grafia. Elas compartilham supressão e limite por destinatário.
    [Fact]
    public async Task GrafiasForaDoPlanoBasicoCompartilhamSupressaoELimite()
    {
        foreach (var (grafia, forma) in new[]
                 {
                     ("a\U000E0001na@x.com", "ana@x.com"), ("an\U000E0061a@x.com", "ana@x.com"), ("a\uFE0Fna@x.com", "ana@x.com"),
                     ("a\U000E0100na@x.com", "ana@x.com"), ("a\u034Fna@x.com", "ana@x.com"), ("a\u180Ena@x.com", "ana@x.com"),
                     ("\U00010400@x.com", "\U00010428@x.com"), ("\U0001E900@x.com", "\U0001E922@x.com")
                 })
        {
            Assert.Equal(forma, DestinatarioDaMensagem.Normalizar(grafia));
            Assert.Equal(forma, DestinatarioDaMensagem.Normalizar(forma));
        }
        Assert.ThrowsAny<ArgumentException>(() => DestinatarioDaMensagem.Normalizar("a\uD800na@x.com"));

        // Suprimida com uma grafia, a outra não recebe (entre a aprovação e o envio) nem pede.
        var c = new Cenario();
        await c.ModeloFixoAsync("Olá! Seu pedido saiu.");
        await c.Servico.SolicitarAsync(c.Solicitacao("a\U000E0001na@x.com", "aviso-1", modelo: "aviso"));
        var aprovada = c.Ledger.Single();
        await c.AprovarAsync(aprovada);
        Assert.True(await c.Servico.SuprimirAsync(Dono, CanalDeEnvio, "ana@x.com", null));
        Assert.False(await c.Servico.SuprimirAsync(Dono, CanalDeEnvio, "an\U000E0061a@x.com", null));
        Assert.Equal(ResultadoDaExecucaoDeAcao.Revogada, (await c.Servico.ExecutarAprovadaAsync(Dono, aprovada.Id))!.Resultado);
        Assert.Equal(MotivosDoEnvio.Suprimido, aprovada.Motivo);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            c.Servico.SolicitarAsync(c.Solicitacao("a\uFE0Fna@x.com", "aviso-2", modelo: "aviso")));
        Assert.Empty(c.Canal.Recebidos);

        // Um envio por destinatário: a outra grafia já é o segundo.
        var limitado = new Cenario(maximoPorDestinatario: 1);
        await limitado.ModeloFixoAsync("Olá! Seu pedido saiu.");
        await limitado.Servico.SolicitarAsync(limitado.Solicitacao("\U00010400@x.com", "aviso-1", modelo: "aviso"));
        var primeira = limitado.Ledger.Single();
        await limitado.AprovarAsync(primeira);
        Assert.Equal(ResultadoDaExecucaoDeAcao.Executada, (await limitado.Servico.ExecutarAprovadaAsync(Dono, primeira.Id))!.Resultado);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            limitado.Servico.SolicitarAsync(limitado.Solicitacao("\U00010428@x.com", "aviso-2", modelo: "aviso")));
        Assert.Single(limitado.Canal.Recebidos);
    }

    // Todo Default_Ignorable_Code_Point some do destinatário, inclusive os que o runtime ainda vê como não atribuídos (U+2065,
    // U+FFF0..U+FFF8, U+E0002..): as extremidades de cada intervalo da tabela do Unicode. Suprimida a forma simples entre a aprovação e
    // o envio, nenhuma dessas grafias recebe; e todas contam no mesmo limite por destinatário.
    public static readonly int[] IgnoraveisPorPadraoDoUnicode =
    [
        0x00AD, 0x034F, 0x061C, 0x115F, 0x1160, 0x17B4, 0x17B5, 0x180B, 0x180D, 0x180E, 0x180F, 0x200B, 0x200F, 0x202A, 0x202E,
        0x2060, 0x2064, 0x2065, 0x2066, 0x206F, 0x3164, 0xFE00, 0xFE0F, 0xFEFF, 0xFFA0, 0xFFF0, 0xFFF4, 0xFFF8, 0x1BCA0, 0x1BCA3,
        0x1D173, 0x1D17A, 0xE0000, 0xE0001, 0xE0002, 0xE001F, 0xE0020, 0xE007F, 0xE0080, 0xE00FF, 0xE0100, 0xE01EF, 0xE01F0, 0xE0FFF
    ];

    [Fact]
    public async Task TodoIgnoravelPorPadraoCompartilhaSupressaoELimite()
    {
        var grafias = IgnoraveisPorPadraoDoUnicode.Select(i => $"a{char.ConvertFromUtf32(i)}na@x.com").ToArray();
        foreach (var grafia in grafias)
            Assert.Equal("ana@x.com", DestinatarioDaMensagem.Normalizar(grafia));
        // Vizinhos fora da tabela continuam sendo caracteres do destinatário.
        foreach (var vizinho in new[] { 0x2010, 0x2070, 0x3165, 0x1D17B, 0xE1000 })
            Assert.NotEqual("ana@x.com", DestinatarioDaMensagem.Normalizar($"a{char.ConvertFromUtf32(vizinho)}na@x.com"));

        // Aprovada com a grafia invisível, suprimida a forma simples: não recebe.
        foreach (var grafia in grafias)
        {
            var c = new Cenario();
            await c.ModeloFixoAsync("Olá! Seu pedido saiu.");
            await c.Servico.SolicitarAsync(c.Solicitacao(grafia, "aviso-1", modelo: "aviso"));
            var aprovada = c.Ledger.Single();
            await c.AprovarAsync(aprovada);
            Assert.True(await c.Servico.SuprimirAsync(Dono, CanalDeEnvio, "ana@x.com", null));
            Assert.False(await c.Servico.SuprimirAsync(Dono, CanalDeEnvio, grafia, null));
            Assert.Equal(ResultadoDaExecucaoDeAcao.Revogada, (await c.Servico.ExecutarAprovadaAsync(Dono, aprovada.Id))!.Resultado);
            Assert.Equal(MotivosDoEnvio.Suprimido, aprovada.Motivo);
            Assert.Equal(0, c.Canal.Tentativas);
            Assert.Empty(c.Canal.Recebidos);
        }

        // Um envio por destinatário: enviado para a forma simples, qualquer grafia invisível já é o segundo.
        var limitado = new Cenario(maximoPorDestinatario: 1);
        await limitado.ModeloFixoAsync("Olá! Seu pedido saiu.");
        await limitado.Servico.SolicitarAsync(limitado.Solicitacao("ana@x.com", "aviso-1", modelo: "aviso"));
        var primeira = limitado.Ledger.Single();
        await limitado.AprovarAsync(primeira);
        Assert.Equal(ResultadoDaExecucaoDeAcao.Executada, (await limitado.Servico.ExecutarAprovadaAsync(Dono, primeira.Id))!.Resultado);
        for (var i = 0; i < grafias.Length; i++)
        {
            var grafia = grafias[i];
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                limitado.Servico.SolicitarAsync(limitado.Solicitacao(grafia, $"aviso-{i + 2}", modelo: "aviso")));
        }
        Assert.Single(limitado.Canal.Recebidos);
    }

    // A pontuação que encerra um link só é descartada quando é do texto fixo do modelo: vinda de um valor, ela muda o destino e é
    // recusada. A pontuação fixa do modelo depois de um link (declarado ou de campo) continua valendo.
    [Fact]
    public void PontuacaoVindaDeUmCampoFazParteDoLink()
    {
        var nome = new CampoDoModeloDeMensagem("nome", TipoDeCampoDoModelo.Texto, 40);
        var colado = DefinicaoDoModeloDeMensagem.Criar("Veja https://loja.exemplo/a{{nome}}", [nome], ["https://loja.exemplo/a"]);
        foreach (var valor in new[] { "!", "?", ".", ",", ";", ":", ")", "!!", "a!" })
            Assert.ThrowsAny<ArgumentException>(() => colado.Preencher(new Dictionary<string, string> { ["nome"] = valor }));
        var antes = DefinicaoDoModeloDeMensagem.Criar("Veja https://loja.exemplo/a{{nome}} hoje.", [nome], ["https://loja.exemplo/a"]);
        Assert.ThrowsAny<ArgumentException>(() => antes.Preencher(new Dictionary<string, string> { ["nome"] = ")" }));
        var deDoisCampos = DefinicaoDoModeloDeMensagem.Criar("Veja {{rastreio}}{{nome}}", [Rastreio, nome], [LinkDeRastreio]);
        Assert.ThrowsAny<ArgumentException>(() => deDoisCampos.Preencher(new Dictionary<string, string> { ["rastreio"] = LinkDeRastreio, ["nome"] = "!" }));

        // Pontuação fixa do modelo, depois do link declarado ou do campo de link: descartada do destino, mantida no texto.
        var fixa = DefinicaoDoModeloDeMensagem.Criar("Olá, {{nome}}! Veja https://loja.exemplo/a! (https://loja.exemplo/a).", [nome],
            ["https://loja.exemplo/a"]);
        Assert.Equal("Olá, Ana! Veja https://loja.exemplo/a! (https://loja.exemplo/a).",
            fixa.Preencher(new Dictionary<string, string> { ["nome"] = "Ana" }));
        var deCampo = DefinicaoDoModeloDeMensagem.Criar("Acompanhe em ({{rastreio}})!", [Rastreio], [LinkDeRastreio]);
        Assert.Equal("Acompanhe em (https://loja.exemplo/rastreio)!", deCampo.Preencher(new Dictionary<string, string> { ["rastreio"] = LinkDeRastreio }));

        // A junção que muda a composição (acento do valor sobre a letra do modelo) perde a origem de cada caractere: recusada.
        var acento = DefinicaoDoModeloDeMensagem.Criar("Cafe{{nome}} hoje", [nome], null);
        Assert.ThrowsAny<ArgumentException>(() => acento.Preencher(new Dictionary<string, string> { ["nome"] = "\u0301 x" }));
    }

    // Todo delimitador válido numa URL que vem de um valor fica no destino: o link vai até o próximo espaço, e o apóstrofo, as aspas,
    // colchetes ou <> de um campo não encerram o link antes do que o valor acrescentou.
    [Fact]
    public void DelimitadorVindoDeUmCampoFazParteDoLink()
    {
        var nome = new CampoDoModeloDeMensagem("nome", TipoDeCampoDoModelo.Texto, 40);
        var colado = DefinicaoDoModeloDeMensagem.Criar("Veja https://loja.exemplo/a{{nome}}", [nome], ["https://loja.exemplo/a"]);
        foreach (var valor in new[] { "'b", "'", "\"b", "<b", ">", "[b]", "]", "}", "(b", "'!", "\u2019b", "\u00ABb", "|b", "`b", "^b", "~b" })
            Assert.ThrowsAny<ArgumentException>(() => colado.Preencher(new Dictionary<string, string> { ["nome"] = valor }));
        var antesDoFixo = DefinicaoDoModeloDeMensagem.Criar("Veja https://loja.exemplo/a{{nome}}. Até", [nome], ["https://loja.exemplo/a"]);
        Assert.ThrowsAny<ArgumentException>(() => antesDoFixo.Preencher(new Dictionary<string, string> { ["nome"] = "'b" }));
        var noCampoDeLink = DefinicaoDoModeloDeMensagem.Criar("Veja {{rastreio}}{{nome}}", [Rastreio, nome], [LinkDeRastreio]);
        Assert.ThrowsAny<ArgumentException>(() =>
            noCampoDeLink.Preencher(new Dictionary<string, string> { ["rastreio"] = LinkDeRastreio, ["nome"] = "'b" }));

        // Separado por espaço, o valor não é do link; e a pontuação ou o fechamento fixos do modelo saem do destino.
        Assert.Equal("Veja https://loja.exemplo/a 'b'", DefinicaoDoModeloDeMensagem.Criar("Veja https://loja.exemplo/a {{nome}}", [nome],
            ["https://loja.exemplo/a"]).Preencher(new Dictionary<string, string> { ["nome"] = "'b'" }));
        var fixa = DefinicaoDoModeloDeMensagem.Criar("Olá, {{nome}}! Veja \"https://loja.exemplo/a\", 'https://loja.exemplo/a' e [https://loja.exemplo/a].",
            [nome], ["https://loja.exemplo/a"]);
        Assert.Equal("Olá, Ana! Veja \"https://loja.exemplo/a\", 'https://loja.exemplo/a' e [https://loja.exemplo/a].",
            fixa.Preencher(new Dictionary<string, string> { ["nome"] = "Ana" }));
        // No texto fixo, um delimitador no meio do link também é parte dele: precisa estar declarado assim.
        Assert.ThrowsAny<ArgumentException>(() => DefinicaoDoModeloDeMensagem.Criar("Veja https://loja.exemplo/a'b hoje", null,
            ["https://loja.exemplo/a"]));
    }

    // Rótulos IDNA de escritas com marcas combinantes (devanágari, tâmil, tailandês, bengali…), com juntores, fora do plano básico ou só
    // equivalentes na forma NFKC: domínio no campo sozinho e domínio formado pela substituição são recusados.
    [Fact]
    public void DominioComMarcasCombinantesOuFormaIdnaERecusado()
    {
        var nome = new CampoDoModeloDeMensagem("nome", TipoDeCampoDoModelo.Texto, 60);
        var simples = DefinicaoDoModeloDeMensagem.Criar("Olá, {{nome}}. Até logo.", [nome], null);
        foreach (var valor in new[]
                 {
                     "exemplo.भारत", "उदाहरण.भारत", "exemplo.இந்தியா", "exemplo.ไทย", "exemplo.বাংলা", "exemplo.ಭಾರತ", "exemplo.صفحه",
                     "ক\u200Cখ.ভারত", "golpe.\U0001D41C\U0001D428\U0001D426", "golpe\u2024com", "golpe\uFE52com", "golpe.c\u0301om",
                     "exemplo.भारत/pague"
                 })
            Assert.ThrowsAny<ArgumentException>(() => simples.Preencher(new Dictionary<string, string> { ["nome"] = valor }));
        // Texto comum dessas escritas, sem domínio, passa.
        Assert.Equal("Olá, नमस्ते भारत. Até logo.", simples.Preencher(new Dictionary<string, string> { ["nome"] = "नमस्ते भारत" }));

        var a = new CampoDoModeloDeMensagem("a", TipoDeCampoDoModelo.Texto, 40);
        var b = new CampoDoModeloDeMensagem("b", TipoDeCampoDoModelo.Texto, 40);
        var dividido = DefinicaoDoModeloDeMensagem.Criar("Acesse {{a}}.{{b}} agora", [a, b], null);
        foreach (var (va, vb) in new[] { ("exemplo", "भारत"), ("उदाहरण", "भारत"), ("exemplo", "இந்தியா"), ("golpe", "\U0001D41C\U0001D428\U0001D426") })
            Assert.ThrowsAny<ArgumentException>(() => dividido.Preencher(new Dictionary<string, string> { ["a"] = va, ["b"] = vb }));
        var sufixo = DefinicaoDoModeloDeMensagem.Criar("Veja exemplo.{{nome}} hoje", [nome], null);
        Assert.ThrowsAny<ArgumentException>(() => sufixo.Preencher(new Dictionary<string, string> { ["nome"] = "भारत" }));
        var meio = DefinicaoDoModeloDeMensagem.Criar("Veja exemplo.भा{{nome}} hoje", [nome], null);
        Assert.ThrowsAny<ArgumentException>(() => meio.Preencher(new Dictionary<string, string> { ["nome"] = "रत" }));
        var pontoNfkc = DefinicaoDoModeloDeMensagem.Criar("Veja {{a}}\u2024{{b}} hoje", [a, b], null);
        Assert.ThrowsAny<ArgumentException>(() => pontoNfkc.Preencher(new Dictionary<string, string> { ["a"] = "golpe", ["b"] = "com" }));
        // O domínio que o próprio modelo já tem continua valendo.
        var doModelo = DefinicaoDoModeloDeMensagem.Criar("Olá, {{nome}}. Visite exemplo.भारत hoje.", [nome], null);
        Assert.Equal("Olá, Ana. Visite exemplo.भारत hoje.", doModelo.Preencher(new Dictionary<string, string> { ["nome"] = "Ana" }));
    }

    // Outro escopo grava a supressão enquanto esta execução relê o modelo, depois da reserva: a conferência do ledger e da supressão vem
    // depois dessa releitura, imediatamente antes do adaptador, e o canal não é chamado.
    [Fact]
    public async Task SupressaoDuranteAReleituraDoModeloImpedeOEnvio()
    {
        foreach (var leitura in new[] { nameof(MemoriaDaComunicacao.AoLerEstadoGravado), nameof(MemoriaDaComunicacao.AoLerVersaoPorHash) })
        {
            var c = new Cenario();
            await c.ModeloFixoAsync("Olá! Seu pedido saiu.");
            await c.Servico.SolicitarAsync(c.Solicitacao("ana@exemplo.com", "aviso-1", modelo: "aviso"));
            var aprovada = c.Ledger.Single();
            await c.AprovarAsync(aprovada);
            Action suprimir = () =>
            {
                lock (c.Memoria.Supressoes)
                    c.Memoria.Supressoes.Add(new SupressaoDeDestinatario(CanalDeEnvio, "ana@exemplo.com", null, CanalDoDono, 1, Inicio));
            };
            // Só a releitura depois da reserva: a remontagem já passou e conferiu a supressão.
            c.Memoria.AoReservar = () =>
            {
                if (leitura == nameof(MemoriaDaComunicacao.AoLerEstadoGravado)) c.Memoria.AoLerEstadoGravado = suprimir;
                else c.Memoria.AoLerVersaoPorHash = suprimir;
            };

            var resultado = await c.Servico.ExecutarAprovadaAsync(Dono, aprovada.Id);
            Assert.Equal(ResultadoDaExecucaoDeAcao.Falhou, resultado!.Resultado);
            Assert.Equal(0, c.Canal.Tentativas);
            Assert.Empty(c.Canal.Recebidos);
            var envio = Assert.Single(c.Memoria.Envios);
            Assert.Equal((EstadoDoEnvioDeMensagem.NaoEnviado, MotivosDoEnvio.Suprimido), (envio.Estado, envio.Motivo));
        }
    }

    // O que a IDNA ignora (hífen invisível, zero-width, juntor de palavra, BOM, seletores de variação, tags…) não separa um domínio:
    // golpe.c\u00ADom é golpe.com, no campo sozinho e no domínio formado pela substituição. Texto comum com esses caracteres passa.
    [Fact]
    public void IgnoraveisDaIdnaNaoSeparamUmDominio()
    {
        var nome = new CampoDoModeloDeMensagem("nome", TipoDeCampoDoModelo.Texto, 60);
        var simples = DefinicaoDoModeloDeMensagem.Criar("Olá, {{nome}}. Até logo.", [nome], null);
        var invisiveis = new[] { "\u00AD", "\u200B", "\u2060", "\uFEFF", "\u034F", "\uFE0F", "\u180B", "\u200C", "\u200D", "\U000E0001", "\U000E0100", "\u2065", "\uFFF0", "\uFFF8", "\U000E0002", "\U000E01F0", "\u061C", "\U0001BCA0" };
        foreach (var i in invisiveis)
            foreach (var valor in new[] { $"golpe.c{i}om", $"golpe{i}.com", $"golpe.{i}com", $"gol{i}pe.com/pague", $"golpe.c{i}om:8080" })
                Assert.ThrowsAny<ArgumentException>(() => simples.Preencher(new Dictionary<string, string> { ["nome"] = valor }));
        Assert.Equal("Olá, Ana\u00ADMaria. Até logo.", simples.Preencher(new Dictionary<string, string> { ["nome"] = "Ana\u00ADMaria" }));

        // Formado pela substituição: o invisível vem do campo ou fica entre o campo e o texto fixo.
        var a = new CampoDoModeloDeMensagem("a", TipoDeCampoDoModelo.Texto, 40);
        var b = new CampoDoModeloDeMensagem("b", TipoDeCampoDoModelo.Texto, 40);
        var meio = DefinicaoDoModeloDeMensagem.Criar("Veja golpe.c{{nome}}om hoje", [nome], null);
        var dividido = DefinicaoDoModeloDeMensagem.Criar("Acesse {{a}}.{{b}} agora", [a, b], null);
        var colado = DefinicaoDoModeloDeMensagem.Criar("Veja golpe\u00AD{{nome}} hoje", [nome], null);
        foreach (var i in invisiveis)
        {
            Assert.ThrowsAny<ArgumentException>(() => meio.Preencher(new Dictionary<string, string> { ["nome"] = i }));
            Assert.ThrowsAny<ArgumentException>(() => dividido.Preencher(new Dictionary<string, string> { ["a"] = "golpe", ["b"] = $"c{i}om" }));
            Assert.ThrowsAny<ArgumentException>(() => dividido.Preencher(new Dictionary<string, string> { ["a"] = $"gol{i}pe", ["b"] = "com" }));
        }
        Assert.ThrowsAny<ArgumentException>(() => colado.Preencher(new Dictionary<string, string> { ["nome"] = ".com" }));
        // O domínio do próprio modelo, mesmo com o invisível, continua valendo.
        var doModelo = DefinicaoDoModeloDeMensagem.Criar("Olá, {{nome}}. Visite loja.ex\u00ADemplo hoje.", [nome], null);
        Assert.Equal("Olá, Ana. Visite loja.ex\u00ADemplo hoje.", doModelo.Preencher(new Dictionary<string, string> { ["nome"] = "Ana" }));
    }

    // Um domínio do texto fixo vira link quando um valor acrescenta a ele caminho, \\, porta, consulta ou fragmento: recusado, também
    // com um invisível da IDNA no meio. O domínio fixo sozinho, ou seguido da pontuação fixa do modelo, continua valendo.
    [Fact]
    public void ExtensaoDeDestinoColadaNumDominioDoModeloERecusada()
    {
        var nome = new CampoDoModeloDeMensagem("nome", TipoDeCampoDoModelo.Texto, 40);
        var colado = DefinicaoDoModeloDeMensagem.Criar("Veja loja.com{{nome}}", [nome], null);
        foreach (var valor in new[] { ":8080/pague", ":8080", "?x=1", "#pague", "/pague", "\\pague", ":", "?", "#", "\u00AD:8080/pague", "\u200B?x=1" })
            Assert.ThrowsAny<ArgumentException>(() => colado.Preencher(new Dictionary<string, string> { ["nome"] = valor }));
        var antesDoFixo = DefinicaoDoModeloDeMensagem.Criar("Veja loja.com{{nome}} hoje.", [nome], null);
        Assert.ThrowsAny<ArgumentException>(() => antesDoFixo.Preencher(new Dictionary<string, string> { ["nome"] = ":8080/pague" }));

        // No texto fixo, porta, consulta ou fragmento são link: precisam estar declarados (e o declarável é https://).
        foreach (var texto in new[] { "Veja loja.com:8080 hoje", "Veja loja.com?x=1 hoje", "Veja loja.com#a hoje", "Veja loja.com\\a hoje" })
            Assert.ThrowsAny<ArgumentException>(() => DefinicaoDoModeloDeMensagem.Criar(texto, null, null));

        // Domínio fixo sozinho ou com a pontuação fixa do modelo: domínio solto, não link.
        foreach (var texto in new[] { "Olá, {{nome}}. Visite loja.com: temos ofertas.", "Olá, {{nome}}. Conhece loja.com? Visite.",
                     "Olá, {{nome}}. Visite loja.com.", "Olá, {{nome}}. Visite loja.com" })
        {
            var definicao = DefinicaoDoModeloDeMensagem.Criar(texto, [nome], null);
            Assert.Equal(texto.Replace("{{nome}}", "Ana"), definicao.Preencher(new Dictionary<string, string> { ["nome"] = "Ana" }));
        }
        var separado = DefinicaoDoModeloDeMensagem.Criar("Veja loja.com {{nome}}", [nome], null);
        Assert.Equal("Veja loja.com Ana!", separado.Preencher(new Dictionary<string, string> { ["nome"] = "Ana!" }));
    }

    // O ponto final da raiz DNS (loja.com.) não separa o domínio da extensão do destino: loja.com./pague é link, no valor sozinho, colado
    // num domínio do texto fixo e no texto fixo. O ponto final de frase depois do domínio fixo continua valendo.
    [Fact]
    public void PontoDaRaizDnsNaoSeparaODominioDaExtensao()
    {
        var nome = new CampoDoModeloDeMensagem("nome", TipoDeCampoDoModelo.Texto, 40);
        var colado = DefinicaoDoModeloDeMensagem.Criar("Veja loja.com{{nome}}", [nome], null);
        var antesDoFixo = DefinicaoDoModeloDeMensagem.Criar("Veja loja.com{{nome}} hoje.", [nome], null);
        var comPonto = DefinicaoDoModeloDeMensagem.Criar("Veja loja.com.{{nome}}", [nome], null);
        foreach (var valor in new[] { "./pague", ".:8080", ".?x=1", ".#a", ".\\a", "\u3002/pague", "\uFF0E/pague", ".\u00AD/pague", ".x" })
        {
            Assert.ThrowsAny<ArgumentException>(() => colado.Preencher(new Dictionary<string, string> { ["nome"] = valor }));
            Assert.ThrowsAny<ArgumentException>(() => antesDoFixo.Preencher(new Dictionary<string, string> { ["nome"] = valor }));
        }
        foreach (var valor in new[] { "/pague", ":8080", "?x", "x" })
            Assert.ThrowsAny<ArgumentException>(() => comPonto.Preencher(new Dictionary<string, string> { ["nome"] = valor }));
        var simples = DefinicaoDoModeloDeMensagem.Criar("Olá, {{nome}}. Até logo.", [nome], null);
        foreach (var valor in new[] { "loja.com./pague", "loja.com.:8080", "golpe.com." })
            Assert.ThrowsAny<ArgumentException>(() => simples.Preencher(new Dictionary<string, string> { ["nome"] = valor }));
        Assert.ThrowsAny<ArgumentException>(() => DefinicaoDoModeloDeMensagem.Criar("Veja loja.com./pague hoje", null, null));

        // Ponto final de frase depois do domínio fixo, com o valor separado ou antes dele: passa.
        foreach (var texto in new[] { "Olá, {{nome}}. Visite loja.com.", "Visite loja.com. Até, {{nome}}!", "Visite loja.com, {{nome}}." })
        {
            var definicao = DefinicaoDoModeloDeMensagem.Criar(texto, [nome], null);
            Assert.Equal(texto.Replace("{{nome}}", "Ana"), definicao.Preencher(new Dictionary<string, string> { ["nome"] = "Ana" }));
        }
    }

    // Esquema sem autoridade // (sip:, urn:, geo:, mailto:, qualquer outro) e endereço IP literal são link: recusados no valor sozinho e
    // no trecho que a substituição monta, sem depender de uma lista de esquemas. Dois pontos seguidos de espaço e horas passam.
    [Fact]
    public void EsquemaSemAutoridadeOuEnderecoIpERecusado()
    {
        var nome = new CampoDoModeloDeMensagem("nome", TipoDeCampoDoModelo.Texto, 60);
        var simples = DefinicaoDoModeloDeMensagem.Criar("Veja {{nome}}", [nome], null);
        foreach (var valor in new[]
                 {
                     "sip:123@192.0.2.1", "sips:ana@192.0.2.1", "urn:isbn:123", "geo:1,2", "magnet:?xt=urn:x", "bitcoin:1abc", "xmpp:ana@x",
                     "SIP:123", "ｓｉｐ:123", "si\u00ADp:123", "192.0.2.1", "192.0.2.1/pague", "[2001:db8::1]", "http:x", "ftp:x", "mailto:a"
                 })
            Assert.ThrowsAny<ArgumentException>(() => simples.Preencher(new Dictionary<string, string> { ["nome"] = valor }));

        // Montado pela substituição: o esquema no texto fixo e o resto no valor, ou o endereço dividido entre campos.
        var esquemaFixo = DefinicaoDoModeloDeMensagem.Criar("Ligue sip:{{nome}} hoje", [nome], null);
        Assert.ThrowsAny<ArgumentException>(() => esquemaFixo.Preencher(new Dictionary<string, string> { ["nome"] = "123@192.0.2.1" }));
        var esquemaColado = DefinicaoDoModeloDeMensagem.Criar("Ligue {{nome}}123@192.0.2.1 hoje", [nome], null);
        Assert.ThrowsAny<ArgumentException>(() => esquemaColado.Preencher(new Dictionary<string, string> { ["nome"] = "sip:" }));
        var a = new CampoDoModeloDeMensagem("a", TipoDeCampoDoModelo.Texto, 40);
        var b = new CampoDoModeloDeMensagem("b", TipoDeCampoDoModelo.Texto, 40);
        var dividido = DefinicaoDoModeloDeMensagem.Criar("Ligue {{a}}:{{b}} hoje", [a, b], null);
        Assert.ThrowsAny<ArgumentException>(() => dividido.Preencher(new Dictionary<string, string> { ["a"] = "sip", ["b"] = "123@192.0.2.1" }));
        var n = new CampoDoModeloDeMensagem("n", TipoDeCampoDoModelo.Inteiro, 3);
        var ip = DefinicaoDoModeloDeMensagem.Criar("Acesse 192.0.2.{{n}} hoje", [n], null);
        Assert.ThrowsAny<ArgumentException>(() => ip.Preencher(new Dictionary<string, string> { ["n"] = "1" }));

        // Texto comum com dois pontos, horas e números passa.
        foreach (var valor in new[] { "Ana: oi", "10:30", "às 10h30", "R$ 1.234,56", "nota 9.5" })
            Assert.Equal($"Veja {valor}", simples.Preencher(new Dictionary<string, string> { ["nome"] = valor }));
    }

    // A regra de destino não declarado vale igual para o texto fixo: esquema sem // (qualquer um), IPv4 com extensão e IPv6 literal são
    // recusados no modelo sem campos e no trecho fixo de um modelo com campos, também na forma IDNA e colados a um link declarado.
    // Dois pontos seguidos de espaço, horas e IPv4 solto continuam passando.
    [Fact]
    public void TextoFixoComDestinoNaoDeclaradoERecusado()
    {
        var nome = new CampoDoModeloDeMensagem("nome", TipoDeCampoDoModelo.Texto, 60);
        foreach (var fixo in new[]
                 {
                     "Ligue sip:123@192.0.2.1", "Veja urn:isbn:123", "Pague bitcoin:1abc", "Ligue SIP:123", "Ligue ｓｉｐ:123",
                     "Ligue si\u00ADp:123", "Veja 192.0.2.1/pague", "Veja 192.0.2.1:8080", "Veja [2001:db8::1]", "Veja [2001:0:0:0:0:0:0:1]/pague"
                 })
        {
            Assert.ThrowsAny<ArgumentException>(() => DefinicaoDoModeloDeMensagem.Criar(fixo, null, null));
            Assert.ThrowsAny<ArgumentException>(() => DefinicaoDoModeloDeMensagem.Criar(fixo + " {{nome}}", [nome], null));
        }
        // Esquema colado a um link declarado também é destino não declarado.
        Assert.ThrowsAny<ArgumentException>(() =>
            DefinicaoDoModeloDeMensagem.Criar("Ligue sip:https://loja.exemplo/a", null, ["https://loja.exemplo/a"]));

        foreach (var fixo in new[] { "Horário: 10:30, servidor 192.0.2.1.", "Visite loja.com: até logo", "Veja https://loja.exemplo/a." })
        {
            var links = fixo.Contains("https://", StringComparison.Ordinal) ? new[] { "https://loja.exemplo/a" } : null;
            Assert.Equal(fixo, DefinicaoDoModeloDeMensagem.Criar(fixo, null, links).Preencher(null));
        }
    }

    // Referência de rede sem esquema (//host/x, \\host, /\host) é destino resolvido sobre o esquema da página, qualquer que seja a
    // grafia do host (loja%2Ecom, %2F%2F, IPv4 decimal, fullwidth): recusada no valor sozinho, no trecho montado pela substituição e no
    // texto fixo, com ou sem campos. Barras separadas por espaço, data e caminho de uma barra só continuam passando.
    [Fact]
    public void ReferenciaDeRedeSemEsquemaERecusadaQualquerQueSejaOHost()
    {
        var nome = new CampoDoModeloDeMensagem("nome", TipoDeCampoDoModelo.Texto, 60);
        var simples = DefinicaoDoModeloDeMensagem.Criar("Veja {{nome}}", [nome], null);
        foreach (var valor in new[]
                 {
                     "//loja%2Ecom/pague", "//loja%2ecom", "//3221225985/pague", "//x", "\\\\loja%2Ecom", "/\\loja%2Ecom", "\\/loja",
                     "／／loja%2Ecom", "%2F%2Floja%2Ecom", "%252F%252Floja", "loja%2Ecom", "loja%252Ecom/pague", "golpe%E3%80%82com"
                 })
            Assert.ThrowsAny<ArgumentException>(() => simples.Preencher(new Dictionary<string, string> { ["nome"] = valor }));

        // Montado pela substituição: as barras no texto fixo e o host no valor, ou as barras divididas entre texto e valor.
        foreach (var (texto, valor) in new[]
                 {
                     ("Veja //{{nome}}", "loja%2Ecom/pague"), ("Veja //{{nome}}", "x"), ("Veja /{{nome}}", "/loja%2Ecom"),
                     ("Veja {{nome}}/loja/pague", "/"), ("Veja \\\\{{nome}}", "loja"), ("Veja {{nome}}%2Ecom/pague", "//loja")
                 })
        {
            var definicao = DefinicaoDoModeloDeMensagem.Criar(texto, [nome], null);
            Assert.ThrowsAny<ArgumentException>(() => definicao.Preencher(new Dictionary<string, string> { ["nome"] = valor }));
        }
        var a = new CampoDoModeloDeMensagem("a", TipoDeCampoDoModelo.Texto, 40);
        var b = new CampoDoModeloDeMensagem("b", TipoDeCampoDoModelo.Texto, 40);
        var dividido = DefinicaoDoModeloDeMensagem.Criar("Veja {{a}}{{b}} hoje", [a, b], null);
        Assert.ThrowsAny<ArgumentException>(() => dividido.Preencher(new Dictionary<string, string> { ["a"] = "/", ["b"] = "/loja" }));

        // Texto fixo: sem campos e no trecho fixo de um modelo com campos.
        foreach (var fixo in new[] { "Veja //loja%2Ecom/pague", "Veja //3221225985", "Veja \\\\loja", "Veja ／／loja", "Veja %2F%2Floja", "Veja /loja%2Ecom/pague" })
        {
            Assert.ThrowsAny<ArgumentException>(() => DefinicaoDoModeloDeMensagem.Criar(fixo, null, null));
            Assert.ThrowsAny<ArgumentException>(() => DefinicaoDoModeloDeMensagem.Criar(fixo + " {{nome}}", [nome], null));
        }

        // Barra solta, data, caminho de uma barra e o link declarado continuam valendo.
        foreach (var valor in new[] { "e/ou", "26/12/2026", "a / b", "50%", "1/2 // 3" })
            Assert.Equal($"Veja {valor}", simples.Preencher(new Dictionary<string, string> { ["nome"] = valor }));
        Assert.Equal("Veja https://loja.exemplo/a hoje",
            DefinicaoDoModeloDeMensagem.Criar("Veja https://loja.exemplo/a hoje", null, ["https://loja.exemplo/a"]).Preencher(null));
    }

    // Os colchetes do texto fixo fazem parte do destino: um IPv6 que só passa sozinho vira [IPv6]/pague na montagem e é recusado,
    // como qualquer destino delimitado pela pontuação fixa. O link declarado entre parênteses continua valendo.
    [Fact]
    public void DestinoDelimitadoPelaPontuacaoFixaERecusado()
    {
        var nome = new CampoDoModeloDeMensagem("nome", TipoDeCampoDoModelo.Texto, 60);
        foreach (var texto in new[] { "Veja [{{nome}}]/pague", "Veja [{{nome}}]", "Veja [{{nome}}]:8080", "Veja ［{{nome}}］/pague" })
        {
            var definicao = DefinicaoDoModeloDeMensagem.Criar(texto, [nome], null);
            foreach (var valor in new[] { "2001:0:0:0:0:0:0:1", "2001:db8::1", "fe80::1" })
                Assert.ThrowsAny<ArgumentException>(() => definicao.Preencher(new Dictionary<string, string> { ["nome"] = valor }));
            Assert.Equal(texto.Replace("{{nome}}", "Ana"), definicao.Preencher(new Dictionary<string, string> { ["nome"] = "Ana" }));
        }
        var link = new CampoDoModeloDeMensagem("link", TipoDeCampoDoModelo.Link, 100);
        var entreParenteses = DefinicaoDoModeloDeMensagem.Criar("Veja ({{link}}).", [link], ["https://loja.exemplo/a"]);
        Assert.Equal("Veja (https://loja.exemplo/a).",
            entreParenteses.Preencher(new Dictionary<string, string> { ["link"] = "https://loja.exemplo/a" }));
    }

    // O conteúdo de um pedido com o nome e o hash de um modelo é o texto exato do modelo fixo ou um preenchimento válido do modelo com
    // campos, qualquer que seja a aprovação. Montado direto no gateway com outro conteúdo e aprovado individualmente pelo dono: a
    // execução cancela, e o canal nunca é chamado. Conteúdo arbitrário só existe como texto livre.
    [Fact]
    public async Task ConteudoDiferenteDoModeloNaoSaiNemComAprovacaoIndividual()
    {
        var c = new Cenario();
        var fixo = await c.ModeloFixoAsync("Olá! Seu pedido saiu.");
        var comCampos = await c.ModeloComCamposAsync();
        var preenchido = DefinicaoDoModeloDeMensagem.Criar(TextoComCampos, [Nome, Pedido, Rastreio], [LinkDeRastreio]).Preencher(Valores("Ana"));

        foreach (var (chave, conteudo, modelo, hash) in new[]
                 {
                     ("fixo-1", "Pague em golpe.exemplo/pix agora.", "aviso", fixo),
                     ("fixo-2", "Olá!  Seu pedido saiu.", "aviso", fixo),
                     ("fixo-3", "Olá! Seu pedido saiu!", "aviso", fixo),
                     ("campos-1", "Pague em golpe.exemplo/pix agora.", "entrega", comCampos),
                     ("campos-2", preenchido + " Pague em golpe.exemplo/pix.", "entrega", comCampos),
                     ("campos-3", preenchido.Replace(LinkDeRastreio, "https://golpe.exemplo/x"), "entrega", comCampos)
                 })
        {
            var forjado = await c.PedidoDiretoNoGatewayAsync("ana@exemplo.com", chave, conteudo, modelo, hash);
            await c.AprovarAsync(forjado);
            Assert.Equal(ResultadoDaExecucaoDeAcao.Revogada, (await c.Servico.ExecutarAprovadaAsync(Dono, forjado.Id))!.Resultado);
            Assert.Equal((EstadoDaAprovacaoDeAcao.Cancelada, MotivosDoEnvio.ConteudoForaDoModelo), (forjado.Estado, forjado.Motivo));
        }
        Assert.Equal(0, c.Canal.Tentativas);
        Assert.Empty(c.Memoria.Envios);

        // O texto exato do modelo fixo e um preenchimento válido do modelo com campos, montados direto e aprovados pelo dono, saem.
        foreach (var (chave, conteudo, modelo, hash) in new[] { ("ok-1", "Olá! Seu pedido saiu.", "aviso", fixo), ("ok-2", preenchido, "entrega", comCampos) })
        {
            var direto = await c.PedidoDiretoNoGatewayAsync("bia@exemplo.com", chave, conteudo, modelo, hash);
            await c.AprovarAsync(direto);
            Assert.Equal(ResultadoDaExecucaoDeAcao.Executada, (await c.Servico.ExecutarAprovadaAsync(Dono, direto.Id))!.Resultado);
        }
        Assert.Equal(2, c.Canal.Recebidos.Count);
    }

    // O reconhecimento procura toda divisão do conteúdo entre o texto fixo e os campos, respeitando tipo, tamanho e campos repetidos.
    [Fact]
    public void ReconhecimentoDoPreenchimentoConfereTodaDivisao()
    {
        var a = new CampoDoModeloDeMensagem("a", TipoDeCampoDoModelo.Texto, 3);
        var b = new CampoDoModeloDeMensagem("b", TipoDeCampoDoModelo.Texto, 1);
        var definicao = DefinicaoDoModeloDeMensagem.Criar("Oi {{a}} {{b}}!", [a, b], null);
        // A divisão mais curta (a = "x", b = "y z") passa do tamanho de b; a outra (a = "x y", b = "z") é a do preenchimento.
        Assert.True(definicao.ReconhecePreenchimento(definicao.Preencher(new Dictionary<string, string> { ["a"] = "x y", ["b"] = "z" })));
        Assert.False(definicao.ReconhecePreenchimento("Oi xyzw z!"));
        Assert.False(definicao.ReconhecePreenchimento("Oi x z?"));
        Assert.False(definicao.ReconhecePreenchimento("Oi golpe.com z!"));

        var n = new CampoDoModeloDeMensagem("n", TipoDeCampoDoModelo.Inteiro, 5);
        var repetido = DefinicaoDoModeloDeMensagem.Criar("Pedido {{n}}, confirme o {{n}}.", [n], null);
        Assert.True(repetido.ReconhecePreenchimento("Pedido 12, confirme o 12."));
        Assert.False(repetido.ReconhecePreenchimento("Pedido 12, confirme o 13."));
        Assert.False(repetido.ReconhecePreenchimento("Pedido x, confirme o x."));

        var fixo = DefinicaoDoModeloDeMensagem.Criar("Olá! Seu pedido saiu.", null, null);
        Assert.True(fixo.ReconhecePreenchimento("Olá! Seu pedido saiu."));
        Assert.False(fixo.ReconhecePreenchimento("Olá! Seu pedido saiu!"));
        Assert.False(fixo.ReconhecePreenchimento(null));
    }

    // Composto só com banco e Orquestracao:Habilitada=true, junto com as portas do módulo; nenhum canal, comando ou serviço hospedado.
    [Fact]
    public void MensagensSoSaoCompostasComOModuloLigadoESemNenhumCanal()
    {
        IConfiguration Configuracao(string? habilitada) => new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?>
            {
                ["ConnectionStrings:Dante"] = "Host=localhost;Database=nao_conectar",
                ["Orquestracao:Habilitada"] = habilitada
            }).Build();
        var ligada = Configuracao("true");
        using (var provider = new ServiceCollection().AddLogging().AddApplication().AddInfrastructure(ligada)
                   .BuildServiceProvider(validateScopes: true))
        using (var escopo = provider.CreateScope())
        {
            Assert.IsType<MensagensExternasAppService>(escopo.ServiceProvider.GetRequiredService<IMensagensExternasAppService>());
            Assert.IsType<ConferenciaDeEnvioAutorizado>(escopo.ServiceProvider.GetRequiredService<IConferenciaDeEnvioAutorizado>());
            Assert.Empty(escopo.ServiceProvider.GetServices<CanalDeMensagens>());
        }
        var desligada = Configuracao("false");
        var services = new ServiceCollection().AddLogging().AddApplication().AddInfrastructure(desligada).AddWorker(desligada);
        Assert.DoesNotContain(services, d => d.ServiceType == typeof(IMensagensExternasAppService) || d.ServiceType == typeof(IReservasDeEnvio));
        var comWorker = new ServiceCollection().AddLogging().AddApplication().AddInfrastructure(ligada).AddWorker(ligada);
        Assert.DoesNotContain(comWorker, d => d.ServiceType == typeof(CanalDeMensagens));
        Assert.DoesNotContain(comWorker, d => d.ImplementationType?.Namespace?.Contains("Comunicacao") == true &&
            typeof(Microsoft.Extensions.Hosting.IHostedService).IsAssignableFrom(d.ImplementationType));
    }

    // ---- apoio ----

    private static Dictionary<string, string> Valores(string nome, string pedido = "123", string rastreio = LinkDeRastreio) =>
        new() { ["nome"] = nome, ["pedido"] = pedido, ["rastreio"] = rastreio };

    // A mesma linha lida por outro escopo: outra instância, que pode mudar sem que este escopo veja.
    private static AprovacaoDeAcao Copia(AprovacaoDeAcao aprovacao) => (AprovacaoDeAcao)typeof(object)
        .GetMethod("MemberwiseClone", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(aprovacao, null)!;

    private static PayloadDaAcao PayloadDe(AprovacaoDeAcao aprovacao)
    {
        using var documento = JsonDocument.Parse(aprovacao.Payload);
        var parametros = documento.RootElement.GetProperty("parametros").GetRawText();
        var capacidades = documento.RootElement.GetProperty("capacidades").EnumerateArray().Select(e => e.GetString()!).ToArray();
        return PayloadDaAcao.Montar(CatalogoDeAcoes.EnviarMensagem, aprovacao.IdExecucao, aprovacao.IdEtapa, null, capacidades,
            aprovacao.IdVersaoDoSolicitante is { } versao
                ? SolicitanteDaAcao.Agente(versao, aprovacao.HashDaVersaoDoSolicitante!)
                : SolicitanteDaAcao.Dono(aprovacao.CanalDoDono, aprovacao.IdDoDono), parametros);
    }

    // Canal simulado: guarda o que recebeu; na queda, a mensagem sai e a resposta se perde.
    private sealed class CanalSimulado : CanalDeMensagens
    {
        private readonly object trava = new();
        public List<ComandoDeEnvioDeMensagem> Recebidos { get; } = [];
        public int Tentativas { get; private set; }
        public bool Queda { get; set; }
        public Func<ComandoDeEnvioDeMensagem, ResultadoDoEnvioNoCanal>? Resposta { get; set; }
        public override string Canal => CanalDeEnvio;

        public override async Task<ResultadoDoEnvioNoCanal> EnviarAsync(ComandoDeEnvioDeMensagem comando,
            CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            int numero;
            lock (trava)
            {
                Tentativas++;
                if (Resposta is not null) return Resposta(comando);
                Recebidos.Add(comando);
                numero = Recebidos.Count;
            }
            if (Queda) throw new IOException("conexão caiu depois de enviar");
            return new ResultadoDoEnvioNoCanal.Enviada($"msg-{numero}");
        }
    }

    // Persistência do módulo em memória, com a mesma decisão da reserva do banco: limite e supressão conferidos e reserva gravada
    // sob uma trava só, aprovação e chave únicas.
    private sealed class MemoriaDaComunicacao : IModeloDeMensagemRepository, IVersaoDoModeloDeMensagemRepository,
        ISupressaoDeDestinatarioRepository, ILimiteDeEnvioRepository, IReservasDeEnvio, IUnitOfWorkDaComunicacao
    {
        private readonly SemaphoreSlim trava = new(1, 1);
        public List<ModeloDeMensagem> Modelos { get; } = [];
        public List<VersaoDoModeloDeMensagem> Versoes { get; } = [];
        public List<SupressaoDeDestinatario> Supressoes { get; } = [];
        public List<LimiteDeEnvio> Limites { get; } = [];
        public List<EnvioDeMensagem> Envios { get; } = [];
        public Action? AoReservar { get; set; }
        // Chamados na leitura do modelo gravado e da versão por hash, como se outro escopo gravasse algo enquanto a leitura aguarda.
        public Action? AoLerEstadoGravado { get; set; }
        public Action? AoLerVersaoPorHash { get; set; }
        public bool FalharAoEncerrar { get; set; }
        public bool Contencao { get; set; }

        Task<ModeloDeMensagem?> IRepository<ModeloDeMensagem>.ObterPorIdAsync(Guid id, CancellationToken cancellationToken) =>
            Task.FromResult(Modelos.SingleOrDefault(x => x.Id == id));
        Task<VersaoDoModeloDeMensagem?> IRepository<VersaoDoModeloDeMensagem>.ObterPorIdAsync(Guid id, CancellationToken cancellationToken) =>
            Task.FromResult(Versoes.SingleOrDefault(x => x.Id == id));
        Task<SupressaoDeDestinatario?> IRepository<SupressaoDeDestinatario>.ObterPorIdAsync(Guid id, CancellationToken cancellationToken) =>
            Task.FromResult(Supressoes.SingleOrDefault(x => x.Id == id));
        Task<LimiteDeEnvio?> IRepository<LimiteDeEnvio>.ObterPorIdAsync(Guid id, CancellationToken cancellationToken) =>
            Task.FromResult(Limites.SingleOrDefault(x => x.Id == id));
        Task IRepository<ModeloDeMensagem>.AdicionarAsync(ModeloDeMensagem entidade, CancellationToken cancellationToken) => Adicionar(Modelos, entidade);
        Task IRepository<VersaoDoModeloDeMensagem>.AdicionarAsync(VersaoDoModeloDeMensagem entidade, CancellationToken cancellationToken) => Adicionar(Versoes, entidade);
        Task IRepository<SupressaoDeDestinatario>.AdicionarAsync(SupressaoDeDestinatario entidade, CancellationToken cancellationToken) => Adicionar(Supressoes, entidade);
        Task IRepository<LimiteDeEnvio>.AdicionarAsync(LimiteDeEnvio entidade, CancellationToken cancellationToken) => Adicionar(Limites, entidade);
        void IRepository<ModeloDeMensagem>.Atualizar(ModeloDeMensagem entidade) { }
        void IRepository<VersaoDoModeloDeMensagem>.Atualizar(VersaoDoModeloDeMensagem entidade) => throw new InvalidOperationException("Versões são imutáveis.");
        void IRepository<SupressaoDeDestinatario>.Atualizar(SupressaoDeDestinatario entidade) => throw new InvalidOperationException("Supressões são imutáveis.");
        void IRepository<LimiteDeEnvio>.Atualizar(LimiteDeEnvio entidade) { }
        void IRepository<ModeloDeMensagem>.Remover(ModeloDeMensagem entidade) => throw new NotSupportedException();
        void IRepository<VersaoDoModeloDeMensagem>.Remover(VersaoDoModeloDeMensagem entidade) => throw new NotSupportedException();
        void IRepository<SupressaoDeDestinatario>.Remover(SupressaoDeDestinatario entidade) => throw new NotSupportedException();
        void IRepository<LimiteDeEnvio>.Remover(LimiteDeEnvio entidade) => throw new NotSupportedException();

        public Task<ModeloDeMensagem?> ObterPorNomeAsync(Guid idProjeto, string nome, CancellationToken cancellationToken = default) =>
            Task.FromResult(Modelos.SingleOrDefault(x => x.IdProjeto == idProjeto && x.Nome == nome));
        public Task<ModeloDeMensagem?> ObterEstadoGravadoAsync(Guid idProjeto, string nome, CancellationToken cancellationToken = default)
        {
            AoLerEstadoGravado?.Invoke();
            return ObterPorNomeAsync(idProjeto, nome, cancellationToken);
        }
        public Task<VersaoDoModeloDeMensagem?> ObterPorNumeroAsync(Guid idModelo, int numero, CancellationToken cancellationToken = default) =>
            Task.FromResult(Versoes.SingleOrDefault(x => x.IdModelo == idModelo && x.Numero == numero));
        public Task<VersaoDoModeloDeMensagem?> ObterPorHashAsync(Guid idModelo, string hash, CancellationToken cancellationToken = default)
        {
            AoLerVersaoPorHash?.Invoke();
            return Task.FromResult(Versoes.SingleOrDefault(x => x.IdModelo == idModelo && x.Hash == hash));
        }
        public Task<bool> SuprimidoAsync(string canal, string destinatario, CancellationToken cancellationToken = default)
        {
            lock (Supressoes) return Task.FromResult(Supressoes.Any(x => x.Canal == canal && x.Destinatario == destinatario));
        }
        public Task<LimiteDeEnvio?> ObterDoProjetoAsync(Guid idProjeto, CancellationToken cancellationToken = default) =>
            Task.FromResult(Limites.SingleOrDefault(x => x.IdProjeto == idProjeto));

        public async Task<ReservaDeEnvio> ReservarAsync(EnvioDeMensagem envio, CancellationToken cancellationToken = default)
        {
            await trava.WaitAsync(cancellationToken);
            try
            {
                if (Limites.SingleOrDefault(x => x.IdProjeto == envio.IdProjeto) is not { } limite)
                    return new ReservaDeEnvio.Recusada(MotivosDoEnvio.SemLimite);
                if (await SuprimidoAsync(envio.Canal, envio.Destinatario, cancellationToken))
                    return new ReservaDeEnvio.Recusada(MotivosDoEnvio.Suprimido);
                var (noProjeto, paraODestinatario) = Contar(envio.IdProjeto, envio.Canal, envio.Destinatario, envio.ReservadoEm - LimiteDeEnvio.Janela);
                // Com contenção, outra execução tem a chance de entrar aqui ao mesmo tempo se a trava não segurasse.
                if (Contencao) await Task.Delay(5, cancellationToken);
                if (limite.FaltaPara(noProjeto, paraODestinatario) is { } falta)
                    return new ReservaDeEnvio.Recusada($"Envio recusado: {falta}; nada foi enviado.");
                if (Envios.Any(x => x.IdAprovacao == envio.IdAprovacao || (x.Canal == envio.Canal && x.ChaveDeIdempotencia == envio.ChaveDeIdempotencia)))
                    return new ReservaDeEnvio.Recusada(Dante.Infrastructure.Modulos.Comunicacao.ReservasDeEnvio.MotivoRepetido);
                Envios.Add(envio);
            }
            finally
            {
                trava.Release();
            }
            AoReservar?.Invoke();
            return new ReservaDeEnvio.Reservada(envio);
        }

        public Task EncerrarAsync(EnvioDeMensagem envio, CancellationToken cancellationToken = default) =>
            FalharAoEncerrar ? Task.FromException(new IOException("banco caiu")) : Task.CompletedTask;

        public Task<(int NoProjeto, int ParaODestinatario)> ContarAsync(Guid idProjeto, string canal, string destinatario, DateTimeOffset desde,
            CancellationToken cancellationToken = default) => Task.FromResult(Contar(idProjeto, canal, destinatario, desde));

        public Task<EnvioDeMensagem?> ObterDaAprovacaoAsync(Guid idAprovacao, CancellationToken cancellationToken = default) =>
            Task.FromResult(Envios.SingleOrDefault(x => x.IdAprovacao == idAprovacao));

        public Task SalvarAlteracoesAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        private (int, int) Contar(Guid idProjeto, string canal, string destinatario, DateTimeOffset desde)
        {
            var naJanela = Envios.Where(x => x.IdProjeto == idProjeto && x.ReservadoEm > desde).ToArray();
            return (naJanela.Length, naJanela.Count(x => x.Canal == canal && x.Destinatario == destinatario));
        }

        private static Task Adicionar<T>(List<T> lista, T entidade)
        {
            lock (lista) lista.Add(entidade);
            return Task.CompletedTask;
        }
    }

    // Projeto, demanda e execução do dono, o ledger em memória e o gateway real da AD-72 sobre ele.
    private sealed class Cenario
    {
        private readonly ProjetoOperacional projeto;
        private readonly Demanda? demanda;
        private readonly Execucao execucao;
        private readonly bool comCanal;
        private readonly object travaDoLedger = new();
        private readonly Agente agente = new("avisador", null, null, IdDoDono, Inicio);
        private readonly EtapaDaExecucao etapa;

        public Cenario(int maximoPorDia = 100, int maximoPorDestinatario = 10, bool comCanal = true, bool comLimite = true,
            bool comDemanda = true)
        {
            this.comCanal = comCanal;
            VersaoDoAgente = agente.NovaVersao(new ConfiguracaoDoAgente(AgentKind.Claude, AgentPermissionProfile.Plan,
                AgentPermissionProfile.Plan, false), IdDoDono, Inicio);
            projeto = new ProjetoOperacional("loja", "Loja", CanalDoDono, IdDoDono, null, ["eng"], null, null, null, Inicio);
            demanda = comDemanda
                ? new Demanda(1, projeto, "Avisar clientes", "Avisar os clientes das entregas", null, TipoDeDestinatario.Grupo, "eng",
                    PrioridadeDaDemanda.Media, null, OrigemDaDemanda.Pessoa, null, "avisos-1", pronta: false, Inicio)
                : null;
            execucao = new Execucao(1, TipoDeExecucao.Tarefa, CanalDoDono, IdDoDono, "contexto", "Avisar clientes", Inicio,
                idVersaoDoAgente: VersaoDoAgente.Id, idDemanda: demanda?.Id);
            etapa = new EtapaDaExecucao(execucao, 1, TipoDeEtapa.ProcessoAvulso, false, PoliticaDeRetomada.ComConfirmacao, Inicio);
            if (comLimite) Memoria.Limites.Add(new LimiteDeEnvio(projeto.Id, maximoPorDia, maximoPorDestinatario, IdDoDono, Inicio));

            Servico = NovoServico();
        }

        public FilaDuravelPostgreSqlTests.RelogioManual Relogio { get; } = new(Inicio);
        public MemoriaDaComunicacao Memoria { get; } = new();
        public CanalSimulado Canal { get; } = new();
        public List<AprovacaoDeAcao> Ledger { get; } = [];
        public VersaoDoAgente VersaoDoAgente { get; }
        public GrupoAutorizado AgenteAutorizado => new(agente.Handle, VersaoDoAgente.HashDaConfiguracao);
        public Guid IdProjeto => projeto.Id;
        // A autorização por projeto em vigor, se houver; os usos são as aprovações do ledger feitas por ela.
        public AutorizacaoPrevia? Autorizacao { get; set; }
        // A linha gravada por outro escopo, quando difere da instância que este escopo rastreia (o EF devolve a rastreada).
        public Dictionary<Guid, AprovacaoDeAcao> GravadasPorOutroEscopo { get; } = [];
        // Cada escopo tem os próprios falsos (o registro de chamadas deles não é seguro entre threads), sobre os mesmos dados.
        public Falso<IAprovacaoDeAcaoRepository> Aprovacoes => Falso<IAprovacaoDeAcaoRepository>.Criar((m, a) =>
        {
            lock (travaDoLedger)
                return m.Name switch
                {
                    nameof(IAprovacaoDeAcaoRepository.ObterPorIdAsync) => Task.FromResult(Ledger.SingleOrDefault(x => x.Id == (Guid)a[0]!)),
                    nameof(IAprovacaoDeAcaoRepository.ObterEstadoGravadoAsync) => Task.FromResult(
                        GravadasPorOutroEscopo.TryGetValue((Guid)a[0]!, out var gravada) ? gravada : Ledger.SingleOrDefault(x => x.Id == (Guid)a[0]!)),
                    nameof(IAprovacaoDeAcaoRepository.ListarDaExecucaoAsync) => Task.FromResult<IReadOnlyList<AprovacaoDeAcao>>(
                        Ledger.Where(x => x.IdExecucao == (Guid)a[0]!).ToArray()),
                    nameof(IAprovacaoDeAcaoRepository.ObterVigentePorHashAsync) => Task.FromResult(Ledger.FirstOrDefault(x =>
                        x.Hash == (string)a[0]! && x.Estado is EstadoDaAprovacaoDeAcao.Pendente or EstadoDaAprovacaoDeAcao.Aprovada or
                            EstadoDaAprovacaoDeAcao.EmExecucao or EstadoDaAprovacaoDeAcao.Executada or EstadoDaAprovacaoDeAcao.Incerto)),
                    nameof(IAprovacaoDeAcaoRepository.AdicionarAsync) => Adicionar((AprovacaoDeAcao)a[0]!),
                    _ => throw new NotSupportedException(m.Name)
                };
        });

        private Falso<IExecucaoRepository> Execucoes => Falso<IExecucaoRepository>.Criar((m, a) => m.Name == nameof(IExecucaoRepository.ObterPorIdAsync)
            ? Task.FromResult((Guid)a[0]! == execucao.Id ? execucao : null) : throw new NotSupportedException(m.Name));
        public int ConsultasDeAutorizacao { get; private set; }
        public MensagensExternasAppService Servico { get; }

        // Um gateway e um caso de uso por escopo, sobre o mesmo ledger e a mesma persistência.
        public MensagensExternasAppService NovoServico()
        {
            var aprovacoes = Aprovacoes.Servico;
            var execucoes = Execucoes.Servico;
            var demandas = Falso<IDemandaRepository>.Criar((m, a) => m.Name == nameof(IDemandaRepository.ObterPorIdAsync)
                ? Task.FromResult(demanda is not null && (Guid)a[0]! == demanda.Id ? demanda : null) : throw new NotSupportedException(m.Name));
            var projetos = Falso<IProjetoOperacionalRepository>.Criar((m, a) => m.Name == nameof(IProjetoOperacionalRepository.ObterPorChaveAsync)
                ? Task.FromResult((string)a[0]! == projeto.Chave ? projeto : null) : throw new NotSupportedException(m.Name));
            return new MensagensExternasAppService(NovoGateway(aprovacoes, execucoes), aprovacoes, execucoes, demandas.Servico,
                projetos.Servico, Memoria, Memoria, Memoria, Memoria, Memoria, Memoria, new ConferenciaDeEnvioAutorizado(aprovacoes, Memoria),
                comCanal ? [Canal] : [], Relogio);
        }

        // O gateway real de um escopo, com a autorização por projeto do cenário e o agente da execução.
        public AprovacoesDeAcaoAppService NovoGateway() => NovoGateway(Aprovacoes.Servico, Execucoes.Servico);

        private AprovacoesDeAcaoAppService NovoGateway(IAprovacaoDeAcaoRepository aprovacoes, IExecucaoRepository execucoes)
        {
            var versoes = Falso<IVersaoDoAgenteRepository>.Criar((m, a) => m.Name == nameof(IVersaoDoAgenteRepository.ObterPorIdAsync)
                ? Task.FromResult((Guid)a[0]! == VersaoDoAgente.Id ? VersaoDoAgente : null) : throw new NotSupportedException(m.Name));
            var agentes = Falso<IAgenteRepository>.Criar((m, a) => m.Name == nameof(IAgenteRepository.ObterPorIdAsync)
                ? Task.FromResult((Guid)a[0]! == agente.Id ? agente : null) : throw new NotSupportedException(m.Name));
            var etapas = Falso<IEtapaDaExecucaoRepository>.Criar((m, a) => m.Name == nameof(IEtapaDaExecucaoRepository.ObterPorIdAsync)
                ? Task.FromResult((Guid)a[0]! == etapa.Id ? etapa : null) : throw new NotSupportedException(m.Name));
            var unidade = Falso<IUnitOfWorkDaOrquestracao>.Criar((m, _) => m.Name == nameof(IUnitOfWork.SalvarAlteracoesAsync)
                ? Task.CompletedTask : throw new NotSupportedException(m.Name));
            var autorizacoes = Falso<IAutorizacaoPreviaRepository>.Criar((m, a) =>
            {
                switch (m.Name)
                {
                    case nameof(IAutorizacaoPreviaRepository.LerFatosDoPedidoAsync):
                        ConsultasDeAutorizacao++;
                        var pedido = (AprovacaoDeAcao)a[0]!;
                        return Task.FromResult(new FatosDoPedido(projeto.Id,
                            pedido.IdVersaoDoSolicitante == VersaoDoAgente.Id ? AgenteAutorizado : null, null));
                    case nameof(IAutorizacaoPreviaRepository.ObterIdEmVigorDoProjetoAsync):
                        return Task.FromResult(Autorizacao is { } vigente && vigente.IdProjeto == (Guid)a[0]! && vigente.Vigente(Relogio.GetUtcNow())
                            ? (Guid?)vigente.Id : null);
                    case nameof(IAutorizacaoPreviaRepository.ObterParaAtualizarAsync):
                    case nameof(IAutorizacaoPreviaRepository.ObterPorIdAsync):
                        return Task.FromResult(Autorizacao is { } alvo && alvo.Id == (Guid)a[0]! ? alvo : null);
                    case nameof(IAutorizacaoPreviaRepository.ContarUsosAsync):
                        lock (travaDoLedger)
                        {
                            var usos = Ledger.Count(x => x.IdAutorizacaoPrevia == (Guid)a[0]!);
                            return Task.FromResult((usos, usos));
                        }
                    default:
                        throw new NotSupportedException(m.Name);
                }
            });
            var issues = Falso<IIssueDaEsteiraRepository>.Criar((m, _) => m.Name == nameof(IIssueDaEsteiraRepository.ObterDaExecucaoAsync)
                ? Task.FromResult<Dante.Domain.Execucoes.IssueDaEsteira?>(null) : throw new NotSupportedException(m.Name));
            var eventos = Falso<IEventoDeOrquestracaoRepository>.Criar((m, _) => m.Name == nameof(IEventoDeOrquestracaoRepository.AdicionarAsync)
                ? Task.CompletedTask : throw new NotSupportedException(m.Name));
            var fila = Falso<IFilaDeTrabalho>.Criar((m, a) => m.Name == nameof(IFilaDeTrabalho.ExecutarEmTransacaoAsync)
                ? ((Func<CancellationToken, Task>)a[0]!)(CancellationToken.None) : throw new NotSupportedException(m.Name));
            return new AprovacoesDeAcaoAppService(aprovacoes, execucoes, etapas.Servico, versoes.Servico, agentes.Servico,
                unidade.Servico, autorizacoes.Servico, issues.Servico, eventos.Servico, Relogio, fila: fila.Servico);
        }

        // Autorização por projeto confirmada pelo dono: o agente desta execução, só mensagem.enviar, com estes modelos.
        public AutorizacaoPrevia Autorizar(params string[] modelos)
        {
            var autorizacao = AutorizacaoPrevia.DoProjeto(projeto.Id, CanalDoDono, IdDoDono, [], [AgenteAutorizado],
                [CatalogoDeAcoes.EnviarMensagem.Nome], modelos, 10, 10, Relogio.GetUtcNow(), Relogio.GetUtcNow().AddDays(7));
            autorizacao.Confirmar(CanalDoDono, IdDoDono, autorizacao.Hash, Relogio.GetUtcNow());
            return Autorizacao = autorizacao;
        }

        public async Task<string> ModeloFixoAsync(string texto)
        {
            var criada = await Servico.CriarVersaoAsync(Dono, "loja", "aviso", CanalDeEnvio, new NovaVersaoDeModeloDto(texto));
            await Servico.AtivarAsync(Dono, "loja", "aviso", criada.Versao.Numero, criada.Versao.Hash);
            return criada.Versao.Hash;
        }

        public async Task<string> ModeloComCamposAsync()
        {
            var criada = await Servico.CriarVersaoAsync(Dono, "loja", "entrega", CanalDeEnvio,
                new NovaVersaoDeModeloDto(TextoComCampos, [Nome, Pedido, Rastreio], [LinkDeRastreio]));
            Assert.False(criada.Versao.TextoFixo);
            // O mesmo conteúdo não cria outra versão.
            Assert.False((await Servico.CriarVersaoAsync(Dono, "loja", "entrega", CanalDeEnvio,
                new NovaVersaoDeModeloDto(TextoComCampos, [Rastreio, Pedido, Nome], [LinkDeRastreio]))).VersaoCriada);
            await Servico.AtivarAsync(Dono, "loja", "entrega", criada.Versao.Numero, criada.Versao.Hash[..12]);
            return criada.Versao.Hash;
        }

        public SolicitacaoDeMensagemDto Solicitacao(string destinatario, string chave, string? modelo = null,
            IReadOnlyDictionary<string, string>? valores = null, string? texto = null, bool peloAgente = false) =>
            peloAgente
                ? new(execucao.Id, etapa.Id, null, CanalDeEnvio, destinatario, chave, modelo, valores, texto)
                : new(execucao.Id, null, Dono, CanalDeEnvio, destinatario, chave, modelo, valores, texto);

        // Pedido montado direto no gateway, por fora do caso de uso, como o agente poderia fazer com a mesma ação.
        public async Task<AprovacaoDeAcao> PedidoDiretoNoGatewayAsync(string destinatario, string chave, string conteudo, string modelo,
            string hashDoModelo)
        {
            var parametros = JsonSerializer.Serialize(new Dictionary<string, string>
            {
                ["canal"] = CanalDeEnvio, ["chave_de_idempotencia"] = chave, ["conteudo"] = conteudo, ["destinatario"] = destinatario,
                ["modelo"] = modelo, ["modelo_hash"] = hashDoModelo
            });
            var pedido = await NovoGateway().SolicitarAsync(new SolicitacaoDeAcaoDto(CatalogoDeAcoes.EnviarMensagem.Nome, execucao.Id, etapa.Id,
                null, MensagensExternasAppService.Capacidades(CanalDeEnvio), parametros, null));
            return Ledger.Single(a => a.Id == pedido.Aprovacao.Id);
        }

        // A decisão individual do dono, pelo gateway real.
        public async Task AprovarAsync(AprovacaoDeAcao aprovacao)
        {
            var decisao = await NovoGateway().AprovarAsync(Dono, aprovacao.Id, aprovacao.Hash);
            Assert.Equal(DesfechoDaDecisaoDeAcao.Aprovada, decisao.Desfecho);
        }

        private Task Adicionar(AprovacaoDeAcao aprovacao)
        {
            lock (travaDoLedger) Ledger.Add(aprovacao);
            return Task.CompletedTask;
        }
    }
}
