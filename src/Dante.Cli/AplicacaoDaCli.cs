using System.Reflection;
using Dante.Application.IntegracaoDeCodigo;
using Dante.Cli.Argumentos;
using Dante.Cli.Saida;
using Dante.Cli.Transporte;

namespace Dante.Cli;

// Execução de um comando da CLI (#361): analisa os argumentos, consulta a fonte do plano e escreve o resultado.
// stdout recebe só dados (ajuda, versão, plano em texto ou JSON, hash de uma credencial gerada); stderr, só erros e
// avisos, sempre com texto fixo da CLI: nunca a mensagem de uma exceção, um valor de configuração, um token ou um
// argumento recebido. O código de saída segue CodigosDeSaida.
// Modo (#362): --modo vence DANTE_MODO; sem nenhum, local. A fonte do modo escolhido é a única consultada: falha do
// remoto não cai para o local, e vice-versa.
// Cadastro (#373): só local. Não aceita --modo e recusa DANTE_MODO diferente de local, sem cair para o local em silêncio.
public sealed class AplicacaoDaCli(Func<ModoDeConexao, IFonteDoPlanoDaEsteira> fontes, TextWriter saida, TextWriter erros,
    Func<string, string?>? ambiente = null, Func<ICofreDaCredencialRemota>? cofre = null,
    Func<TextWriter, TextWriter, Cadastro.CadastroLocal>? cadastro = null,
    Func<Dante.Infrastructure.AcessoWeb.CofreDoAcessoWeb>? acessoWeb = null)
{
    // Uma fonte só, qualquer que seja o modo (testes do formato e da composição local).
    public AplicacaoDaCli(IFonteDoPlanoDaEsteira fonte, TextWriter saida, TextWriter erros)
        : this(_ => fonte, saida, erros)
    {
    }

    private readonly Func<string, string?> variaveis = ambiente ?? (_ => null);

    public async Task<int> ExecutarAsync(IReadOnlyList<string> args, CancellationToken cancellationToken = default)
    {
        var comando = AnalisadorDeArgumentos.Analisar(args);
        switch (comando)
        {
            case ComandoDaCli.Ajuda ajuda:
                saida.Write(ajuda.Topico switch
                {
                    null => TextosDeAjuda.Geral,
                    AnalisadorDeArgumentos.TopicoRemoto => TextosDeAjuda.Remoto,
                    AnalisadorDeArgumentos.TopicoCadastro => TextosDeAjuda.Cadastro,
                    AnalisadorDeArgumentos.TopicoWeb => TextosDeAjuda.Web,
                    _ => TextosDeAjuda.EsteiraPlano
                });
                return CodigosDeSaida.Sucesso;
            case ComandoDaCli.Versao:
                saida.WriteLine($"dante {Versao()}");
                return CodigosDeSaida.Sucesso;
            case ComandoDaCli.Invalido invalido:
                erros.WriteLine($"erro: {invalido.Mensagem}");
                erros.WriteLine(invalido.Topico is null ? "Use: dante --help" : $"Use: dante {invalido.Topico} --help");
                return CodigosDeSaida.UsoInvalido;
            case ComandoDaCli.PlanoDaEsteira plano:
                return await PlanoAsync(plano, cancellationToken);
            case ComandoDaCli.GerarCredencialRemota:
                return GerarCredencial();
            case ComandoDaCli.CadastroAgenteCriar or ComandoDaCli.CadastroGrupoCriar or ComandoDaCli.CadastroGrupoAtivar
                or ComandoDaCli.CadastroListar:
                return await CadastroAsync(comando, cancellationToken);
            case ComandoDaCli.WebCodigoGerar or ComandoDaCli.WebSessoesListar or ComandoDaCli.WebSessoesRevogar:
                return Web(comando);
            default:
                erros.WriteLine("erro: comando não suportado.");
                return CodigosDeSaida.UsoInvalido;
        }
    }

    private async Task<int> PlanoAsync(ComandoDaCli.PlanoDaEsteira comando, CancellationToken cancellationToken)
    {
        var modo = comando.Modo;
        if (modo is null && variaveis(ConfiguracaoDoModoRemoto.VariavelDoModo) is { Length: > 0 } doAmbiente)
        {
            modo = AnalisadorDeArgumentos.LerModo(doAmbiente);
            if (modo is null)
            {
                erros.WriteLine($"erro: {ConfiguracaoDoModoRemoto.VariavelDoModo} inválida: use local ou remoto.");
                erros.WriteLine($"Use: dante {AnalisadorDeArgumentos.TopicoEsteiraPlano} --help");
                return CodigosDeSaida.UsoInvalido;
            }
        }

        PlanoDaEsteiraJson.PlanoJson plano;
        try
        {
            plano = await fontes(modo ?? ModoDeConexao.Local).PlanejarAsync(comando.Pedido, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            erros.WriteLine("erro: consulta interrompida; nada foi executado.");
            return CodigosDeSaida.Cancelado;
        }
        catch (ConfiguracaoLocalInvalidaException invalida)
        {
            erros.WriteLine($"erro: configuração local do host inválida ({invalida.Parte}). Confira a configuração do " +
                "serviço (dante.env/appsettings); o mesmo problema impediria o Worker de subir. Nada foi lido.");
            return CodigosDeSaida.ConfiguracaoInvalida;
        }
        catch (FalhaDoModoRemotoException falha)
        {
            return Remoto(falha);
        }
        catch (Exception)
        {
            erros.WriteLine("erro: falha interna ao montar o plano; nada foi executado. Detalhes não são exibidos para " +
                "não expor configuração do host.");
            return CodigosDeSaida.FalhaInterna;
        }

        if (comando.Json) saida.WriteLine(PlanoDaEsteiraJson.Serializar(plano));
        else PlanoDaEsteiraTexto.Escrever(plano, saida);
        return plano.Situacao == nameof(SituacaoDoPlanoDaEsteira.AguardandoAutorizacaoHumana)
            ? CodigosDeSaida.Sucesso
            : CodigosDeSaida.PlanoBloqueado;
    }

    private async Task<int> CadastroAsync(ComandoDaCli comando, CancellationToken cancellationToken)
    {
        if (variaveis(ConfiguracaoDoModoRemoto.VariavelDoModo) is { Length: > 0 } modo && modo != "local")
        {
            erros.WriteLine($"erro: o cadastro só existe no modo local, no próprio host; {ConfiguracaoDoModoRemoto.VariavelDoModo} " +
                "pede outro modo. Nada foi lido.");
            erros.WriteLine($"Use: dante {AnalisadorDeArgumentos.TopicoCadastro} --help");
            return CodigosDeSaida.UsoInvalido;
        }
        if (cadastro is null)
        {
            erros.WriteLine("erro: o cadastro local não está disponível neste executável.");
            return CodigosDeSaida.FalhaInterna;
        }
        Cadastro.CadastroLocal local;
        try
        {
            local = cadastro(saida, erros);
        }
        catch (ConfiguracaoLocalInvalidaException invalida)
        {
            erros.WriteLine($"erro: configuração local do host inválida ({invalida.Parte}). Nada foi lido nem gravado.");
            return CodigosDeSaida.ConfiguracaoInvalida;
        }
        return await local.ExecutarAsync(comando, cancellationToken);
    }

    // Acesso web do dono (#405, AD-136): só local, sobre o estado do host. Habilitação, diretório e permissões são
    // conferidos pelo próprio cofre; qualquer falha recusa com texto fixo, sem caminho nem valor de configuração.
    private int Web(ComandoDaCli comando)
    {
        if (variaveis(ConfiguracaoDoModoRemoto.VariavelDoModo) is { Length: > 0 } modo && modo != "local")
        {
            erros.WriteLine($"erro: o acesso web só é administrado no host; {ConfiguracaoDoModoRemoto.VariavelDoModo} " +
                "pede outro modo. Nada foi lido.");
            erros.WriteLine($"Use: dante {AnalisadorDeArgumentos.TopicoWeb} --help");
            return CodigosDeSaida.UsoInvalido;
        }
        try
        {
            var cofre = (acessoWeb ?? AcessoWeb.AcessoWebLocal.DoHost)();
            switch (comando)
            {
                case ComandoDaCli.WebCodigoGerar:
                    saida.WriteLine(cofre.EmitirCodigo());
                    erros.WriteLine($"Código de uso único, válido por {cofre.Parametros.ValidadeDoCodigo.TotalMinutes:0} " +
                        $"minuto(s) e {cofre.Parametros.TentativasPorCodigo} tentativa(s). Gerar outro invalida este.");
                    return CodigosDeSaida.Sucesso;
                case ComandoDaCli.WebSessoesListar:
                    var sessoes = cofre.Listar();
                    foreach (var sessao in sessoes)
                        saida.WriteLine($"{sessao.Id}  criada {Data(sessao.CriadaEm)}  renovada {Data(sessao.RenovadaEm)}  " +
                            $"expira {Data(sessao.ExpiraEm)}  limite {Data(sessao.Limite)}");
                    if (sessoes.Count == 0) erros.WriteLine("Nenhuma sessão ativa.");
                    return CodigosDeSaida.Sucesso;
                case ComandoDaCli.WebSessoesRevogar { Id: null }:
                    erros.WriteLine($"{cofre.RevogarTodas()} sessão(ões) revogada(s).");
                    return CodigosDeSaida.Sucesso;
                case ComandoDaCli.WebSessoesRevogar { Id: { } id }:
                    erros.WriteLine(cofre.Revogar(id)
                        ? "Sessão revogada."
                        : "Nenhuma sessão ativa com esse Id (já revogada ou expirada); nada mudou.");
                    return CodigosDeSaida.Sucesso;
                default:
                    erros.WriteLine("erro: comando não suportado.");
                    return CodigosDeSaida.UsoInvalido;
            }
        }
        catch (ConfiguracaoLocalInvalidaException invalida)
        {
            erros.WriteLine($"erro: configuração local do host inválida ({invalida.Parte}). Nada foi lido nem gravado.");
            return CodigosDeSaida.ConfiguracaoInvalida;
        }
        catch (Dante.Infrastructure.AcessoWeb.AcessoWebInvalidoException invalido)
        {
            erros.WriteLine($"erro: {invalido.Message} Nada foi lido nem gravado.");
            return CodigosDeSaida.ConfiguracaoInvalida;
        }
        catch (Dante.Infrastructure.AcessoWeb.AcessoWebIndisponivelException indisponivel)
        {
            erros.WriteLine($"erro: {indisponivel.Message} Nada foi gravado.");
            return CodigosDeSaida.ConfiguracaoInvalida;
        }

        static string Data(DateTimeOffset data) =>
            data.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture);
    }

    // O token nasce aqui, vai direto para o cofre e só o hash sai no stdout, para o operador declarar no host.
    private int GerarCredencial()
    {
        try
        {
            var destino = cofre?.Invoke() ?? ConfiguracaoDoModoRemoto.Cofre(variaveis);
            var token = CredencialRemota.Gerar();
            destino.Gravar(token);
            saida.WriteLine(CredencialRemota.Hash(token));
            erros.WriteLine($"Credencial gravada ({destino.Descricao}). Declare o hash acima no host " +
                "(CliRemota:Clientes:<cliente>:HashDoToken); o token não é exibido.");
            return CodigosDeSaida.Sucesso;
        }
        catch (FalhaDoModoRemotoException falha)
        {
            return Remoto(falha);
        }
    }

    private int Remoto(FalhaDoModoRemotoException falha)
    {
        var origem = falha.Origem ?? "cofre de credenciais";
        var (codigo, mensagem) = falha.Falha switch
        {
            FalhaDoModoRemoto.ConfiguracaoInvalida => (CodigosDeSaida.ConfiguracaoInvalida,
                $"configuração do modo remoto inválida ({falha.Origem ?? ConfiguracaoDoModoRemoto.VariavelDaUrl}). Use " +
                "https://host[:porta]/ (http:// só para localhost), sem usuário, senha, query ou fragmento, e caminho " +
                "absoluto para o arquivo do token. Nada foi enviado."),
            FalhaDoModoRemoto.CredencialAusente => (CodigosDeSaida.AutenticacaoRecusada,
                $"credencial do modo remoto não encontrada ({origem}). Gere com: dante remoto credencial gerar. " +
                "Nada foi enviado."),
            FalhaDoModoRemoto.CredencialInsegura => (CodigosDeSaida.AutenticacaoRecusada,
                $"a credencial do modo remoto ({origem}) não está protegida: o arquivo pode ser lido por outros usuários, " +
                "é um link simbólico ou fica num diretório que outros podem alterar. Restrinja ao dono (chmod 600 no " +
                "arquivo, 700 no diretório). Nada foi enviado nem gravado."),
            FalhaDoModoRemoto.CredencialMalformada => (CodigosDeSaida.AutenticacaoRecusada,
                $"o conteúdo da credencial ({origem}) não é um token da CLI. Nada foi enviado."),
            FalhaDoModoRemoto.CredencialJaExiste => (CodigosDeSaida.ConfiguracaoInvalida,
                $"já existe uma credencial ({origem}); nada foi sobrescrito. Para trocar, remova-a e revogue o hash " +
                "antigo no host (veja dante remoto --help)."),
            FalhaDoModoRemoto.CofreIndisponivel => (CodigosDeSaida.ConfiguracaoInvalida,
                $"não foi possível usar o cofre da credencial ({origem}). Nada foi enviado."),
            FalhaDoModoRemoto.NaoAutenticado => (CodigosDeSaida.AutenticacaoRecusada,
                "o host recusou a credencial (desconhecida ou revogada). Nada foi lido."),
            FalhaDoModoRemoto.AcessoNegado => (CodigosDeSaida.AutenticacaoRecusada,
                "o host negou o acesso: a credencial não tem permissão para este repositório ou operação. Nada foi lido."),
            FalhaDoModoRemoto.EndpointIndisponivel => (CodigosDeSaida.FalhaRemota,
                "o host não oferece o endpoint remoto da CLI (desabilitado por padrão). Nada foi lido."),
            FalhaDoModoRemoto.LimiteDeTaxa => (CodigosDeSaida.FalhaRemota,
                "limite do host atingido (consultas do cliente ou tentativas sem autenticação desta origem); tente de " +
                "novo em um minuto."),
            FalhaDoModoRemoto.PedidoRecusado => (CodigosDeSaida.FalhaRemota,
                "o host recusou o pedido como inválido (versões diferentes da CLI e do host?). Nada foi lido."),
            FalhaDoModoRemoto.FalhaNoHost => (CodigosDeSaida.FalhaRemota,
                "falha interna no host ao montar o plano. Nada foi executado."),
            FalhaDoModoRemoto.Rede => (CodigosDeSaida.FalhaRemota,
                "não foi possível falar com o host remoto (rede, nome ou porta)."),
            FalhaDoModoRemoto.Tls => (CodigosDeSaida.FalhaRemota,
                "conexão TLS recusada: o certificado do host não é confiável para este endereço. Nada foi enviado."),
            FalhaDoModoRemoto.TempoEsgotado => (CodigosDeSaida.FalhaRemota,
                "o host remoto não respondeu a tempo."),
            _ => (CodigosDeSaida.FalhaRemota,
                "resposta do host fora do contrato dante.esteira.plano/v1; nada foi exibido.")
        };
        erros.WriteLine($"erro: {mensagem}");
        return codigo;
    }

    public static string Versao()
    {
        var informada = typeof(AplicacaoDaCli).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()
            ?.InformationalVersion;
        return string.IsNullOrWhiteSpace(informada) ? "0.0.0" : SanitizacaoDoPlano.Texto(informada);
    }
}
