using System.Data.Common;
using System.Text.Json.Nodes;
using Dante.Application.Agentes;
using Dante.Application.Grupos;
using Dante.Cli.Argumentos;
using Dante.Cli.Transporte;
using Dante.Infrastructure.Data.Orquestracao;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Dante.Cli.Cadastro;

// Cadastro administrativo local (#373): dante cadastro agente criar, grupo criar, grupo ativar e listar, sobre os
// mesmos ICadastroDeAgentesAppService e ICadastroDeGruposAppService do Telegram, pela mesma composição local do plano
// (ComposicaoLocal). A CLI só traduz o JSON para os DTOs e escreve o resultado: nenhuma regra de domínio vive aqui.
// Ordem, sempre fail-closed:
// 1. destino (--banco), conexão só do ambiente e, nas gravações, autor (--autor), sem abrir conexão;
// 2. o JSON de entrada, sem abrir conexão;
// 3. composição e conferência de migrations pendentes do ledger: o cadastro nunca migra;
// 4. intenção na auditoria local, o AppService (uma transação) e o resultado na auditoria.
// stdout recebe só dados; stderr, textos fixos da CLI ou a mensagem do próprio domínio numa recusa.
public sealed class CadastroLocal(IConfiguration ambiente, IConfiguration arquivo, string homeDoHost, TextWriter saida,
    TextWriter erros, AuditoriaDoCadastroLocal? auditoria = null, Action<IServiceCollection>? configurar = null)
{
    private readonly AuditoriaDoCadastroLocal auditoria = auditoria ??
        new AuditoriaDoCadastroLocal(AuditoriaDoCadastroLocal.PadraoNoHome(homeDoHost));

    // A configuração do executável: o appsettings.json ao lado dele (sem a conexão) e o ambiente do processo, que é a
    // única fonte da conexão. Nunca argumentos de linha de comando.
    public static CadastroLocal DoHost(TextWriter saida, TextWriter erros)
    {
        IConfiguration arquivo;
        try
        {
            arquivo = new ConfigurationBuilder()
                .AddJsonFile(Path.Combine(AppContext.BaseDirectory, "appsettings.json"), optional: true, reloadOnChange: false)
                .Build();
        }
        catch (Exception erro) when (erro is InvalidDataException or FormatException or IOException)
        {
            throw new ConfiguracaoLocalInvalidaException("appsettings.json", erro);
        }
        return new CadastroLocal(new ConfigurationBuilder().AddEnvironmentVariables().Build(), arquivo,
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), saida, erros);
    }

    public async Task<int> ExecutarAsync(ComandoDaCli comando, CancellationToken cancellationToken)
    {
        try
        {
            return comando switch
            {
                ComandoDaCli.CadastroListar listar => await ListarAsync(listar, cancellationToken),
                ComandoDaCli.CadastroAgenteCriar agente => await AgenteAsync(agente, cancellationToken),
                ComandoDaCli.CadastroGrupoCriar grupo => await GrupoAsync(grupo, cancellationToken),
                ComandoDaCli.CadastroGrupoAtivar ativar => await AtivarAsync(ativar, cancellationToken),
                _ => throw new ArgumentOutOfRangeException(nameof(comando))
            };
        }
        catch (CadastroLocalRecusadoException recusa)
        {
            erros.WriteLine($"erro: {recusa.Message}");
            return CodigosDeSaida.ConfiguracaoInvalida;
        }
        catch (ConfiguracaoLocalInvalidaException invalida)
        {
            erros.WriteLine($"erro: configuração local do host inválida ({invalida.Parte}). Nada foi lido nem gravado.");
            return CodigosDeSaida.ConfiguracaoInvalida;
        }
        catch (EntradaDoCadastroInvalidaException invalida)
        {
            erros.WriteLine($"erro: {invalida.Message} Nada foi lido do banco.");
            erros.WriteLine($"Use: dante {AnalisadorDeArgumentos.TopicoCadastro} --help");
            return CodigosDeSaida.UsoInvalido;
        }
        catch (RecusaDoDominio recusa)
        {
            erros.WriteLine($"erro: cadastro recusado: {recusa.Message} Nada foi gravado.");
            return CodigosDeSaida.CadastroRecusado;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            erros.WriteLine("erro: cadastro interrompido; confira com dante cadastro listar antes de repetir.");
            return CodigosDeSaida.Cancelado;
        }
        catch (FalhaDoBanco)
        {
            erros.WriteLine("erro: não foi possível ler o banco de destino; nada foi gravado. Detalhes não são exibidos para " +
                "não expor configuração do host.");
            return CodigosDeSaida.FalhaInterna;
        }
        catch (Exception)
        {
            erros.WriteLine("erro: falha interna no cadastro. Confira com dante cadastro listar antes de repetir; detalhes " +
                "não são exibidos para não expor configuração do host.");
            return CodigosDeSaida.FalhaInterna;
        }
    }

    // ---- operações ----

    private async Task<int> ListarAsync(ComandoDaCli.CadastroListar comando, CancellationToken cancellationToken)
    {
        var (destino, configuracao) = Conferir(comando.Banco);
        await using var provider = ComposicaoLocal.Compor(configuracao, homeDoHost, configurar);
        await using var escopo = provider.CreateAsyncScope();
        await ConferirMigrationsAsync(escopo.ServiceProvider, cancellationToken);
        IReadOnlyList<AgenteDto> agentes;
        IReadOnlyList<GrupoDeAgentesDto> grupos;
        try
        {
            agentes = await escopo.ServiceProvider.GetRequiredService<ICadastroDeAgentesAppService>()
                .ListarAsync(comando.Arquivados, cancellationToken);
            grupos = await escopo.ServiceProvider.GetRequiredService<ICadastroDeGruposAppService>()
                .ListarAsync(comando.Arquivados, cancellationToken);
        }
        catch (DbException erro)
        {
            throw new FalhaDoBanco(erro);
        }
        SaidaDoCadastro.Listagem(saida, destino, agentes, grupos, comando.Json);
        return CodigosDeSaida.Sucesso;
    }

    private async Task<int> AgenteAsync(ComandoDaCli.CadastroAgenteCriar comando, CancellationToken cancellationToken)
    {
        var (destino, configuracao) = Conferir(comando.Banco);
        var autor = ConfiguracaoDoCadastroLocal.ConferirAutor(configuracao, comando.Autor);
        var novo = Dominio(() => EntradaDoCadastro.Agente(comando.Arquivo, autor.Id));
        if (EntradaDoCadastro.ConsultaOCatalogo(novo))
            erros.WriteLine("aviso: modelo ou esforço informados: o catálogo do driver será consultado ao salvar (processo " +
                "efêmero da CLI do agente, sem turno nem sessão).");
        var alvo = new JsonObject { ["handle"] = novo.Handle, ["driver"] = novo.Configuracao.Driver.ToString() };
        return await GravarAsync("agente-criar", autor, destino, configuracao, alvo, async servicos =>
        {
            var criado = await servicos.GetRequiredService<ICadastroDeAgentesAppService>().CriarAsync(novo, cancellationToken);
            return (new JsonObject
            {
                ["versao"] = criado.VersaoAtual?.Numero, ["hash"] = criado.VersaoAtual?.HashDaConfiguracao
            }, () => SaidaDoCadastro.AgenteCriado(saida, destino, criado, comando.Json));
        }, cancellationToken);
    }

    private async Task<int> GrupoAsync(ComandoDaCli.CadastroGrupoCriar comando, CancellationToken cancellationToken)
    {
        var (destino, configuracao) = Conferir(comando.Banco);
        var autor = ConfiguracaoDoCadastroLocal.ConferirAutor(configuracao, comando.Autor);
        var novo = Dominio(() => EntradaDoCadastro.Grupo(comando.Arquivo, autor.Id));
        var alvo = new JsonObject { ["nome"] = novo.Nome };
        return await GravarAsync("grupo-criar", autor, destino, configuracao, alvo, async servicos =>
        {
            var criado = await servicos.GetRequiredService<ICadastroDeGruposAppService>().CriarAsync(novo, cancellationToken);
            return (new JsonObject
            {
                ["versao"] = criado.VersaoAtual?.Numero, ["hash"] = criado.VersaoAtual?.HashDaConfiguracao
            }, () => SaidaDoCadastro.GrupoCriado(saida, destino, criado, comando.Json));
        }, cancellationToken);
    }

    private async Task<int> AtivarAsync(ComandoDaCli.CadastroGrupoAtivar comando, CancellationToken cancellationToken)
    {
        var (destino, configuracao) = Conferir(comando.Banco);
        var autor = ConfiguracaoDoCadastroLocal.ConferirAutor(configuracao, comando.Autor);
        var alvo = new JsonObject
        {
            ["nome"] = comando.Nome, ["versao"] = comando.NumeroDaVersao, ["hashConfirmado"] = comando.Hash
        };
        return await GravarAsync("grupo-ativar", autor, destino, configuracao, alvo, async servicos =>
        {
            // A confirmação é a do domínio (GrupoDeAgentes.Ativar): hash ou prefixo de ao menos 12 caracteres da versão.
            var ativado = await servicos.GetRequiredService<ICadastroDeGruposAppService>()
                .AtivarAsync(comando.Nome, comando.NumeroDaVersao, comando.Hash, autor.Id, cancellationToken);
            return (new JsonObject
            {
                ["versaoAtiva"] = ativado.NumeroDaVersaoAtiva, ["hash"] = ativado.VersaoAtiva?.HashDaConfiguracao
            }, () => SaidaDoCadastro.GrupoAtivado(saida, destino, ativado, comando.Json));
        }, cancellationToken);
    }

    // ---- apoio ----

    // Destino e conexão conferidos sem abrir conexão; a configuração composta é a do arquivo com o ambiente por cima,
    // e a conexão só pode ter vindo do ambiente.
    private (DestinoDoCadastro Destino, IConfiguration Configuracao) Conferir(string banco)
    {
        var destino = ConfiguracaoDoCadastroLocal.LerDestino(banco);
        ConfiguracaoDoCadastroLocal.ConferirConexao(ambiente, arquivo, destino);
        var configuracao = new ConfigurationBuilder().AddConfiguration(arquivo).AddConfiguration(ambiente).Build();
        return (destino, configuracao);
    }

    private async Task<int> GravarAsync(string nome, AutorDoCadastro autor, DestinoDoCadastro destino,
        IConfiguration configuracao, JsonObject alvo,
        Func<IServiceProvider, Task<(JsonObject Detalhe, Action Escrever)>> gravar, CancellationToken cancellationToken)
    {
        await using var provider = ComposicaoLocal.Compor(configuracao, homeDoHost, configurar);
        await using var escopo = provider.CreateAsyncScope();
        await ConferirMigrationsAsync(escopo.ServiceProvider, cancellationToken);

        var operacao = auditoria.Intencao(nome, autor, destino, alvo);
        (JsonObject Detalhe, Action Escrever) gravado;
        try
        {
            gravado = await gravar(escopo.ServiceProvider);
        }
        catch (Exception erro) when (DoDominio(erro))
        {
            TentarResultado(operacao, "recusado", CodigosDeSaida.CadastroRecusado, new JsonObject { ["mensagem"] = erro.Message });
            throw new RecusaDoDominio(erro.Message);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            TentarResultado(operacao, "interrompido", CodigosDeSaida.Cancelado, null);
            throw;
        }
        catch (Exception)
        {
            TentarResultado(operacao, "falha", CodigosDeSaida.FalhaInterna, null);
            throw;
        }

        gravado.Escrever();
        try
        {
            auditoria.Resultado(operacao, "gravado", CodigosDeSaida.Sucesso, gravado.Detalhe);
        }
        catch (CadastroLocalRecusadoException)
        {
            erros.WriteLine("erro: o cadastro foi gravado, mas o resultado não pôde ser registrado na auditoria local " +
                $"({auditoria.Caminho}); registre-o manualmente.");
            return CodigosDeSaida.FalhaInterna;
        }
        return CodigosDeSaida.Sucesso;
    }

    // O cadastro nunca migra: com migration pendente do ledger, nada é lido nem gravado.
    private static async Task ConferirMigrationsAsync(IServiceProvider servicos, CancellationToken cancellationToken)
    {
        IEnumerable<string> pendentes;
        try
        {
            pendentes = await servicos.GetRequiredService<OrquestracaoDbContext>().Database
                .GetPendingMigrationsAsync(cancellationToken);
        }
        catch (Exception erro) when (erro is DbException or InvalidOperationException)
        {
            throw new FalhaDoBanco(erro);
        }
        if (pendentes.Any())
            throw new CadastroLocalRecusadoException("o banco de destino tem migrations do ledger pendentes; o cadastro nunca " +
                "migra. Migre antes, por autorização própria. Nada foi gravado.");
    }

    private void TentarResultado(AuditoriaDoCadastroLocal.Operacao operacao, string situacao, int codigo, JsonObject? detalhe)
    {
        try
        {
            auditoria.Resultado(operacao, situacao, codigo, detalhe);
        }
        catch (CadastroLocalRecusadoException)
        {
            erros.WriteLine($"aviso: o resultado ({situacao}) não pôde ser registrado na auditoria local.");
        }
    }

    // Recusa de regra do domínio ou da Application (texto do próprio D.A.N.T.E.): ArgumentException ou
    // InvalidOperationException lançadas por código Dante.*. A mesma exceção vinda do EF, do Npgsql ou do runtime é falha
    // interna, e a mensagem dela nunca é exibida.
    private static bool DoDominio(Exception erro) =>
        erro is ArgumentException or InvalidOperationException &&
        erro.TargetSite?.DeclaringType?.FullName?.StartsWith("Dante.", StringComparison.Ordinal) == true;

    // Construtores do domínio chamados ao ler o JSON (passo do roteiro, continuidade) recusam pela regra deles.
    private static T Dominio<T>(Func<T> ler)
    {
        try
        {
            return ler();
        }
        catch (Exception erro) when (DoDominio(erro))
        {
            throw new RecusaDoDominio(erro.Message);
        }
    }

    private sealed class RecusaDoDominio(string mensagem) : Exception(mensagem);

    private sealed class FalhaDoBanco(Exception causa) : Exception("Falha ao ler o banco.", causa);
}
