using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Dante.Application.Supervisao;
using Dante.Cli.Supervisao;
using static Dante.Cli.Painel.DadosDoPainel;

namespace Dante.Cli.Painel;

// Terminal do painel: tecla, pergunta e escrita. Separado para os testes conduzirem o painel sem console.
public interface ITerminalDoPainel
{
    (int Largura, int Altura) Tamanho { get; }
    // Nulo se nenhuma tecla chegou no prazo.
    Task<ConsoleKeyInfo?> TeclaAsync(TimeSpan prazo, CancellationToken cancellationToken);
    // Nulo ou vazio: desistência.
    string? Perguntar(string pergunta);
    void Desenhar(IReadOnlyList<string> linhas);
    void MostrarTexto(string titulo, string texto);
}

// Painel interativo (dante tui; #369, AD-100). É um cliente da supervisão local, como a CLI: cada tecla vira um comando que já
// existe, com as mesmas recusas. Nada é decidido, guardado ou deduzido aqui, e o que aprova ou ativa pede os 12 primeiros
// caracteres do hash, digitados.
//
// Com eventos ao vivo (#410, AD-135), a tela só é consultada de novo quando chega evento, quando a conexão volta e, por
// segurança, a cada SegurancaAoVivo (cadastros e autorizações não geram evento de execução). Com a conexão caída, volta na hora à
// consulta a cada Atualizacao: a primeira consulta é imediata, e se ela falhar a tela esvazia em vez de mostrar dado velho.
public sealed class PainelInterativo(Func<string[], CancellationToken, Task<RespostaDaSupervisao>> enviar, ITerminalDoPainel terminal,
    Func<string, string>? lerArquivo = null, EventosDoPainel? eventos = null, TimeProvider? relogio = null)
{
    internal static readonly TimeSpan Atualizacao = TimeSpan.FromSeconds(3);
    internal static readonly TimeSpan SegurancaAoVivo = TimeSpan.FromSeconds(15);
    // Com eventos, a tecla é esperada em fatias curtas para o evento aparecer logo.
    private static readonly TimeSpan Batida = TimeSpan.FromMilliseconds(500);
    private const int TamanhoMaximoDoCadastro = 24 * 1024;
    private readonly DadosDoPainel dados = new(enviar);
    private readonly Func<string, string> lerArquivo = lerArquivo ?? LerCadastro;
    private readonly TimeProvider relogio = relogio ?? TimeProvider.System;
    private EstadoDoPainel estado = new();
    private DateTimeOffset ultimaConsulta = DateTimeOffset.MinValue;
    // O resumo das últimas 24 h é lido no ledger: uma vez por minuto basta, e a tela não espera por ele a cada tecla.
    internal static readonly TimeSpan IntervaloDoResumo = TimeSpan.FromMinutes(1);
    private DateTimeOffset proximoResumo = DateTimeOffset.MinValue;

    public EstadoDoPainel Estado => estado;

    public async Task ExecutarAsync(CancellationToken cancellationToken)
    {
        using var fim = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var aoVivo = eventos is null ? Task.CompletedTask : Task.Run(() => eventos.ExecutarAsync(fim.Token), CancellationToken.None);
        try
        {
            await AtualizarAsync(cancellationToken);
            while (!cancellationToken.IsCancellationRequested)
            {
                var (largura, altura) = terminal.Tamanho;
                terminal.Desenhar(TelaDoPainel.Desenhar(estado, largura, altura));
                var tecla = await terminal.TeclaAsync(eventos is null ? Atualizacao : Batida, cancellationToken);
                if (tecla is not null && !await TratarAsync(tecla.Value, cancellationToken)) return;
                // Também depois de cada tecla: navegando sem parar, a queda da conexão e os prazos valem do mesmo jeito.
                await AoTempoAsync(cancellationToken);
            }
        }
        finally
        {
            await fim.CancelAsync();
            try { await aoVivo; }
            catch (OperationCanceledException) { }
        }
    }

    // A cada volta do laço, com ou sem tecla: decide se consulta de novo.
    internal async Task AoTempoAsync(CancellationToken cancellationToken)
    {
        var aoVivo = eventos?.AoVivo == true;
        var novidade = eventos?.ConsumirNovidade() == true;
        var passou = relogio.GetUtcNow() - ultimaConsulta;
        // Ao vivo: evento, conexão recém-voltada ou a segurança. Sem conexão: a consulta periódica, e já na hora em que ela cai.
        var consultar = aoVivo ? novidade || !estado.AoVivo || passou >= SegurancaAoVivo : estado.AoVivo || passou >= Atualizacao;
        estado = estado with { AoVivo = aoVivo };
        if (consultar) await AtualizarAsync(cancellationToken);
    }

    // Falso: sair.
    internal async Task<bool> TratarAsync(ConsoleKeyInfo tecla, CancellationToken cancellationToken)
    {
        switch (tecla.Key)
        {
            case ConsoleKey.Q or ConsoleKey.Escape:
                return false;
            case ConsoleKey.UpArrow or ConsoleKey.DownArrow:
                estado = estado with
                {
                    Selecionada = Math.Clamp(estado.Selecionada + (tecla.Key == ConsoleKey.UpArrow ? -1 : 1), 0, Math.Max(0, estado.Linhas.Count - 1))
                };
                return true;
            case ConsoleKey.Tab:
                await IrAsync((SecaoDoPainel)(((int)estado.Secao + 1) % TelaDoPainel.Secoes.Length), cancellationToken);
                return true;
            case ConsoleKey.Enter:
                await DetalharAsync(cancellationToken);
                return true;
        }
        if (tecla.KeyChar is >= '1' and <= '5')
        {
            await IrAsync((SecaoDoPainel)(tecla.KeyChar - '1'), cancellationToken);
            return true;
        }
        if (Comando(char.ToLowerInvariant(tecla.KeyChar)) is { } comandos)
        {
            estado = estado with { Aviso = "" };
            foreach (var comando in comandos)
                if (!await AgirAsync(comando, cancellationToken)) break;
            var aviso = estado.Aviso;
            await AtualizarAsync(cancellationToken);
            if (estado.Conectado) estado = estado with { Aviso = aviso };
        }
        return true;
    }

    private async Task IrAsync(SecaoDoPainel secao, CancellationToken cancellationToken)
    {
        estado = estado with { Secao = secao, Linhas = [], Selecionada = 0, Aviso = "" };
        await AtualizarAsync(cancellationToken);
    }

    internal async Task AtualizarAsync(CancellationToken cancellationToken)
    {
        try
        {
            ultimaConsulta = relogio.GetUtcNow();
            var anterior = estado.Atual?.Chave;
            var (linhas, contas) = await dados.LerAsync(estado.Secao, cancellationToken);
            var resumo = estado.Resumo;
            if (relogio.GetUtcNow() >= proximoResumo || !estado.Conectado)
            {
                resumo = await dados.ResumoAsync(cancellationToken);
                proximoResumo = relogio.GetUtcNow() + IntervaloDoResumo;
            }
            // A seleção fica no mesmo item, não na mesma posição: a lista muda sozinha entre uma tecla e outra.
            var indice = linhas.Select((l, i) => (l, i)).Where(p => p.l.Chave == anterior).Select(p => p.i).DefaultIfEmpty(
                Math.Clamp(estado.Selecionada, 0, Math.Max(0, linhas.Count - 1))).First();
            estado = estado with
            {
                Linhas = linhas, Contas = contas, Resumo = resumo, Selecionada = indice, AtualizadoEm = DateTimeOffset.Now, Conectado = true,
                Aviso = estado.Conectado ? estado.Aviso : ""
            };
        }
        catch (Exception falha) when (Falha(falha) && !cancellationToken.IsCancellationRequested)
        {
            // Dado velho com ação embaixo seria pior que tela vazia; o cabeçalho (contas e esteira) e a hora da última
            // atualização também saem, para nada na tela parecer atual sem resposta do Worker.
            estado = estado with { Linhas = [], Contas = "", Resumo = "", AtualizadoEm = null, Conectado = false, Aviso = Mensagem(falha) };
        }
    }

    // Os comandos da tecla na seção, ou nulo se ela não faz nada ali ou a pessoa desistiu.
    private IReadOnlyList<string[]>? Comando(char tecla)
    {
        var linha = estado.Atual;
        switch (estado.Secao, tecla)
        {
            case (SecaoDoPainel.Projetos, 'a') when linha is not null:
                return Autorizar(linha.Chave);
            case (SecaoDoPainel.Projetos, 'c') when linha is not null && Texto(linha.Dados, "id") is { Length: > 0 } operacao:
                return Resposta("Demandas em andamento ao mesmo tempo: ") is { } demandas && Resposta("Sessões de agente ao mesmo tempo: ") is { } sessoes
                    ? [["operacao-capacidade", operacao, demandas, sessoes]] : null;
            case (SecaoDoPainel.Projetos, 'p' or 'r' or 'x') when linha is not null && Texto(linha.Dados, "id") is { Length: > 0 } id:
                return tecla == 'x' && !Confirmado($"Revogar a autorização de {linha.Chave}? Não volta atrás. Digite sim: ") ? null
                    : [[tecla switch { 'p' => "autorizacao-pausar", 'r' => "autorizacao-retomar", _ => "autorizacao-revogar" }, id]];
            case (SecaoDoPainel.Grupos or SecaoDoPainel.Agentes, 'n'):
                return Criar(estado.Secao == SecaoDoPainel.Grupos ? "grupo-criar" : "agente-criar");
            case (SecaoDoPainel.Grupos, 'a') when linha is not null:
                return HashDigitado($"Ativar {linha.Chave} v{Texto(linha.Dados, "versaoAtual")}", Texto(linha.Dados, "hashDaConfiguracao")) is { } hash
                    ? [["grupo-ativar", linha.Chave, Texto(linha.Dados, "versaoAtual"), hash]] : null;
            case (SecaoDoPainel.Grupos or SecaoDoPainel.Agentes, 'd' or 'r') when linha is not null:
                var tipo = estado.Secao == SecaoDoPainel.Grupos ? "grupo" : "agente";
                return tecla == 'd' && !Confirmado($"Desativar {linha.Chave}? Digite sim: ") ? null
                    : [[$"{tipo}-{(tecla == 'd' ? "desativar" : "reativar")}", linha.Chave]];
            case (SecaoDoPainel.Execucoes, 'c') when linha is not null:
                return Confirmado($"Cancelar {linha.Chave}? Digite sim: ") ? [["cancelar", linha.Chave]] : null;
            case (SecaoDoPainel.Execucoes, 'r') when linha is not null:
                return [["esteira-retomar", linha.Chave]];
            case (SecaoDoPainel.Aprovacoes, 'a' or 'x') when linha is not null:
                return Decidir(linha, tecla == 'a');
            default:
                return null;
        }
    }

    private IReadOnlyList<string[]>? Autorizar(string alias)
    {
        if (Resposta($"Grupos de {alias}, separados por vírgula: ") is not { } grupos ||
            Resposta("Demandas em andamento ao mesmo tempo: ") is not { } demandas ||
            Resposta("Sessões de agente ao mesmo tempo: ") is not { } sessoes ||
            Resposta("Ações (todas, ou a lista separada por vírgula): ") is not { } acoes) return null;
        return [["operacao-propor", alias, grupos, demandas, sessoes, acoes]];
    }

    private IReadOnlyList<string[]>? Criar(string comando)
    {
        if (Resposta("Arquivo JSON do cadastro (caminho completo): ") is not { } caminho) return null;
        try
        {
            return [[comando, lerArquivo(caminho)]];
        }
        catch (Exception falha) when (falha is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            estado = estado with { Aviso = "O arquivo não pôde ser lido ou passa de 24 KiB." };
            return null;
        }
    }

    private IReadOnlyList<string[]>? Decidir(LinhaDoPainel linha, bool aprovar)
    {
        var codigo = Texto(linha.Dados, "codigo");
        if (linha.Chave.StartsWith("resultado:", StringComparison.Ordinal))
        {
            if (!aprovar) return Confirmado($"Recusar o resultado de {codigo}? A execução é cancelada. Digite sim: ") ? [["artefato-recusar", codigo]] : null;
            var artefato = linha.Dados.TryGetProperty("pedidoPendente", out var pedido) ? Texto(pedido, "hashDoArtefato") : "";
            return HashDigitado($"Aprovar o resultado de {codigo}", artefato) is { } hashDoArtefato
                ? [["artefato-aprovar", codigo, hashDoArtefato]] : null;
        }
        var id = Texto(linha.Dados, "id");
        if (Texto(linha.Dados, "estado") == "Aprovada")
            return aprovar && Confirmado("Executar a ação já aprovada? Digite sim: ") ? [["executar", id]] : null;
        if (!aprovar) return [["recusar", id]];
        return HashDigitado($"Aprovar e executar: {Texto(linha.Dados, "descricao")}", Texto(linha.Dados, "hash")) is { } hash
            ? [["aprovar", id, hash], ["executar", id]] : null;
    }

    // Falso interrompe a sequência: nada é executado depois de uma recusa.
    private async Task<bool> AgirAsync(string[] comando, CancellationToken cancellationToken)
    {
        RespostaDaSupervisao resposta;
        try
        {
            resposta = await enviar(comando, cancellationToken);
        }
        catch (Exception falha) when (Falha(falha) && !cancellationToken.IsCancellationRequested)
        {
            estado = estado with { Aviso = "Sem resposta do Worker; confira o estado antes de repetir." };
            return false;
        }
        var feito = resposta.Codigo == 0;
        estado = estado with { Aviso = feito ? "Feito." : resposta.Erro ?? Motivo(resposta.Dados) };
        // A proposta só vale depois do hash: mostra o conteúdo e confirma na mesma passada.
        if (feito && comando[0] == "operacao-propor" && resposta.Dados is { } proposta)
        {
            terminal.MostrarTexto("Operação proposta: confira antes de confirmar", Legivel(proposta));
            if (HashDigitado("Confirmar esta operação", Texto(proposta, "hash")) is not { } hash)
            {
                estado = estado with { Aviso = "Proposta não confirmada; nada foi autorizado." };
                return false;
            }
            return await AgirAsync(["autorizacao-confirmar", Texto(proposta, "id"), hash], cancellationToken);
        }
        return feito;
    }

    private async Task DetalharAsync(CancellationToken cancellationToken)
    {
        if (estado.Atual is not { } linha) return;
        var detalhe = linha.Dados;
        if (estado.Secao == SecaoDoPainel.Execucoes)
            try
            {
                if (await enviar(["estado", linha.Chave], cancellationToken) is { Codigo: 0, Dados: { } completo }) detalhe = completo;
            }
            catch (Exception falha) when (Falha(falha) && !cancellationToken.IsCancellationRequested)
            {
                estado = estado with { Aviso = Mensagem(falha) };
            }
        terminal.MostrarTexto(linha.Chave, Legivel(detalhe));
    }

    // ---- apoio ----

    // Devolve o hash completo só se a pessoa digitou o começo certo.
    private string? HashDigitado(string acao, string hash)
    {
        if (hash.Length < 12) return null;
        var digitado = terminal.Perguntar($"{TelaDoPainel.Limpar(acao)}. Hash {hash[..12]}. Digite os 12 caracteres: ")?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(digitado)) return null;
        if (digitado.Length >= 12 && hash.StartsWith(digitado, StringComparison.Ordinal)) return hash;
        estado = estado with { Aviso = "O hash digitado não confere; nada foi feito." };
        return null;
    }

    private bool Confirmado(string pergunta) => terminal.Perguntar(pergunta)?.Trim().ToLowerInvariant() == "sim";

    private string? Resposta(string pergunta) => terminal.Perguntar(pergunta)?.Trim() is { Length: > 0 } resposta ? resposta : null;

    private static string Motivo(JsonElement? dados) => dados is { } d &&
        new[] { "motivo", "desfecho", "resultado" }.Select(c => Texto(d, c)).FirstOrDefault(t => t.Length > 0) is { } motivo
            ? $"Não feito: {motivo}." : "O Worker recusou.";

    // JSON indentado; cada linha ainda passa pela limpeza de controle ao ser mostrada.
    private static string Legivel(JsonElement dados) => JsonSerializer.Serialize(dados, new JsonSerializerOptions
    {
        WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    });

    private static bool Falha(Exception falha) => falha is IOException or SocketException or UnauthorizedAccessException or JsonException
        or InvalidDataException or OperationCanceledException;

    private static string Mensagem(Exception falha) => falha is RecusaDoWorkerException
        ? falha.Message : "Canal local indisponível. Confira a conta e se o Worker está ativo.";

    private static string LerCadastro(string caminho)
    {
        var info = new FileInfo(caminho);
        if (!info.Exists || info.LinkTarget is not null || info.Length > TamanhoMaximoDoCadastro) throw new IOException();
        return File.ReadAllText(caminho, Encoding.UTF8);
    }

    internal static async Task<int> AbrirAsync(TextWriter erros, CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsLinux() || Console.IsInputRedirected || Console.IsOutputRedirected)
        {
            await erros.WriteLineAsync("dante tui exige um terminal interativo no host Linux do Worker.");
            return CodigosDeSaida.ConfiguracaoInvalida;
        }
        using var terminal = new TerminalDoConsole();
        try
        {
            await new PainelInterativo(Enviar, terminal, eventos: new EventosDoPainel(Acompanhar)).ExecutarAsync(cancellationToken);
            return CodigosDeSaida.Sucesso;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return CodigosDeSaida.Cancelado;
        }

        static Task<RespostaDaSupervisao> Enviar(string[] args, CancellationToken token) => OperatingSystem.IsLinux()
            ? ClienteDaSupervisao.EnviarAoWorkerAsync(args, token) : throw new IOException("Só Linux.");

        static Task<RespostaDaSupervisao> Acompanhar(string[] args, Func<JsonElement, CancellationToken, Task> aoReceber,
            CancellationToken token) => OperatingSystem.IsLinux()
            ? ClienteDaSupervisao.AcompanharNoWorkerAsync(args, aoReceber, token) : throw new IOException("Só Linux.");
    }
}
