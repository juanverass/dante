using System.Text.RegularExpressions;
using Dante.Application.Supervisao;
using Dante.Cli.Painel;
using Dante.Domain.Execucoes;
using Dante.Worker.Supervisao;
using static Dante.Tests.FilaDuravelPostgreSqlTests;
using static Dante.Tests.PainelInterativoTests;

namespace Dante.Tests;

// #369 (AD-100): o painel contra os comandos reais da supervisão, com PostgreSQL e a esteira de teste: nomes de campo, cadastro por
// arquivo, autorização confirmada na tela, Issue assumida e cancelamento.
public sealed partial class RoteiroPelaFilaEndToEndTests
{
    [PostgreSqlFact]
    public async Task PainelCadastraAutorizaEAcompanhaPelosComandosReais()
    {
        await using var banco = await FilaAsync();
        await using var e = await EsteiraDeTeste.CriarAsync(banco);
        e.Issue(7, "Única");
        var comandos = new ComandosDaSupervisao(e.A.Escopos, e.A.Executor, e.A.Jobs, e.A.Sinal);
        // O hash pedido na tela é digitado como uma pessoa faria.
        var terminal = new TerminalFalso();
        var respostas = new Queue<string>();
        terminal.Responder = pergunta => Regex.Match(pergunta, "Hash ([0-9a-f]{12})") is { Success: true } m ? m.Groups[1].Value : respostas.Dequeue();
        var arquivos = new Dictionary<string, string>
        {
            ["/a.json"] = """{"handle":"claude-dois","configuracao":{"driver":"Claude","podeEscrever":true,"perfilPadrao":"Auto","perfilMaximo":"Auto","capacidades":["Implementar"],"repositorios":["@first"]}}""",
            ["/ruim.json"] = """{"handle":"x","banco":"nao"}"""
        };
        var painel = new PainelInterativo((args, token) => AtenderAsync(args, token), terminal, caminho => arquivos[caminho]);
        async Task TeclarAsync(string teclas)
        {
            foreach (var t in teclas) Assert.True(await painel.TratarAsync(Tecla(t), default));
        }

        respostas.Enqueue("/ruim.json");
        await TeclarAsync("3n");
        Assert.Contains("Cadastro inválido", painel.Estado.Aviso);
        respostas.Enqueue("/a.json");
        await TeclarAsync("n");
        Assert.Equal(["claude-dev", "claude-dois", "codex-rev"], painel.Estado.Linhas.Select(l => l.Chave).Order());
        Assert.Equal(["Claude", "sim"], new[] { painel.Estado.Linhas.Single(l => l.Chave == "claude-dois") }.SelectMany(l => new[] { l.Colunas[2], l.Colunas[5] }));
        // Instruções do agente não saem do Worker.
        Assert.DoesNotContain("Implemente com testes", painel.Estado.Linhas.Select(l => l.Dados.GetRawText()).Aggregate(string.Concat));

        await TeclarAsync("2");
        Assert.Equal(["eng", "v1", "v1"], new[] { painel.Estado.Atual!.Colunas[0], painel.Estado.Atual.Colunas[2], painel.Estado.Atual.Colunas[3] });
        Assert.Contains("dev=claude-dev*", painel.Estado.Atual.Colunas[4]);

        await TeclarAsync("1");
        Assert.Equal("pronto para autorizar", painel.Estado.Atual!.Colunas[5]);
        foreach (var r in new[] { "eng", "1", "1", "todas" }) respostas.Enqueue(r);
        await TeclarAsync("a");
        Assert.True(painel.Estado.Aviso == "Feito.", painel.Estado.Aviso);
        Assert.Equal(["@first", "Ativa", "0/1", "sem limite", "permanente"], painel.Estado.Atual!.Colunas.Take(5));

        await e.AteAsync(() => e.Implementando().Length == 1);
        await painel.AtualizarAsync(default);
        Assert.Equal("1/1", painel.Estado.Atual!.Colunas[2]);
        foreach (var r in new[] { "2", "1" }) respostas.Enqueue(r);
        await TeclarAsync("c");
        Assert.True(painel.Estado.Aviso == "Feito.", painel.Estado.Aviso);
        Assert.Equal("1/2", painel.Estado.Atual!.Colunas[2]);
        await TeclarAsync("4");
        Assert.Equal("@first#7", painel.Estado.Atual!.Colunas[2]);
        respostas.Enqueue("sim");
        await TeclarAsync("c");
        await e.AteAsync(async () => await Escalar(banco, $"SELECT count(*) FROM orquestracao.issues_da_esteira WHERE estado = {(int)EstadoDaIssueDaEsteira.Encerrada}") == 1);
        respostas.Enqueue("sim");
        await TeclarAsync("1x");
        Assert.Equal("pronto para autorizar", painel.Estado.Atual!.Colunas[5]);

        async Task<RespostaDaSupervisao> AtenderAsync(string[] args, CancellationToken token)
        {
            // Como o socket: recusa de regra vira resposta, não exceção.
            try { return await comandos.AtenderAsync(1000, new(ProtocoloDaSupervisao.Versao, args), token); }
            catch (Exception recusa) when (recusa is ArgumentException or InvalidOperationException) { return new(3, Erro: recusa.Message); }
        }
    }
}
