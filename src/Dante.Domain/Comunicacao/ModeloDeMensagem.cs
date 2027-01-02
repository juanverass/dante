using System.Text.RegularExpressions;
using Dante.Domain.Comum;
using Dante.Domain.Execucoes;
using Dante.Domain.Grupos;

namespace Dante.Domain.Comunicacao;

public enum EstadoDoModeloDeMensagem
{
    // Sem versão ativada: nenhum pedido usa o modelo.
    Inativo = 0,
    Ativo = 1,
    // A versão ativa fica registrada, mas nenhum pedido novo nem envio a usa.
    Desativado = 2
}

// Modelo de mensagem externa de um projeto operacional (#429, AD-127), no padrão da skill (AD-115) e do grupo (AD-69): a
// identidade (projeto, nome e canal, imutáveis) fica separada do conteúdo, que vive em versões imutáveis com hash. Só a versão
// ativada por decisão do dono, vinculada ao hash que ele viu, é usada num pedido e num envio.
public sealed class ModeloDeMensagem : EntidadeBase
{
    public const int TamanhoMaximoDoNome = 64;
    public const int TamanhoMaximoDoCanal = 50;
    // Reservado para o pedido de texto livre, que nunca vem de um modelo.
    public const string NomeDoTextoLivre = "texto-livre";

    private static readonly Regex FormatoDoNome = new("^[a-z][a-z0-9-]{1,63}$", RegexOptions.CultureInvariant);
    private static readonly Regex FormatoDoCanal = new("^[a-z][a-z0-9_-]{1,49}$", RegexOptions.CultureInvariant);

    private ModeloDeMensagem()
    {
    }

    public ModeloDeMensagem(Guid idProjeto, string nome, string canal, long idDoCriador, DateTimeOffset criadoEm)
    {
        if (idProjeto == Guid.Empty) throw new ArgumentException("Projeto obrigatório.", nameof(idProjeto));
        if (!NomeValido(nome))
            throw new ArgumentException(
                $"Nome de modelo inválido: de 2 a {TamanhoMaximoDoNome} caracteres minúsculos (letras, números e -), começando por " +
                $"letra, e diferente de {NomeDoTextoLivre}.", nameof(nome));
        IdProjeto = idProjeto;
        Nome = nome;
        Canal = ExigirCanal(canal);
        IdDoCriador = idDoCriador;
        CriadoEm = criadoEm.ToUniversalTime();
        AtualizadoEm = CriadoEm;
    }

    public Guid IdProjeto { get; private set; }
    public string Nome { get; private set; } = "";
    public string Canal { get; private set; } = "";
    public EstadoDoModeloDeMensagem Estado { get; private set; } = EstadoDoModeloDeMensagem.Inativo;
    public Guid? IdVersaoAtual { get; private set; }
    public int NumeroDaVersaoAtual { get; private set; }
    public Guid? IdVersaoAtiva { get; private set; }
    public int? NumeroDaVersaoAtiva { get; private set; }
    public string? HashAtivo { get; private set; }
    public long? IdDoAtivador { get; private set; }
    public DateTimeOffset? AtivadoEm { get; private set; }
    public long IdDoCriador { get; private set; }
    public DateTimeOffset CriadoEm { get; private set; }
    public DateTimeOffset AtualizadoEm { get; private set; }

    public static bool NomeValido(string? nome) =>
        nome is not null && FormatoDoNome.IsMatch(nome) && nome != NomeDoTextoLivre && InspecaoDeCredenciais.EmTexto(nome) is null;

    public static bool CanalValido(string? canal) => canal is not null && FormatoDoCanal.IsMatch(canal);

    public static string ExigirCanal(string? canal) => CanalValido(canal)
        ? canal!
        : throw new ArgumentException("Canal inválido: de 2 a 50 caracteres minúsculos (letras, números, _ e -), começando por letra.",
            nameof(canal));

    // Pode ser usado num pedido ou num envio agora, exatamente com este hash.
    public bool UsaAgora(string? hash) => Estado == EstadoDoModeloDeMensagem.Ativo && HashAtivo is not null && HashAtivo == hash;

    // Conteúdo novo é a próxima versão; o mesmo conteúdo de uma versão existente não cria outra (quem chama confere o hash).
    public VersaoDoModeloDeMensagem NovaVersao(DefinicaoDoModeloDeMensagem definicao, long idDoAutor, DateTimeOffset quando)
    {
        ArgumentNullException.ThrowIfNull(definicao);
        var versao = new VersaoDoModeloDeMensagem(this, NumeroDaVersaoAtual + 1, definicao, idDoAutor, quando);
        IdVersaoAtual = versao.Id;
        NumeroDaVersaoAtual = versao.Numero;
        AtualizadoEm = quando.ToUniversalTime();
        return versao;
    }

    // Quem ativa confirma o hash que viu (inteiro ou prefixo de ao menos 12 caracteres); uma versão adulterada nunca é ativada.
    public void Ativar(VersaoDoModeloDeMensagem versao, string hashConfirmado, long idDoAutor, DateTimeOffset quando)
    {
        ArgumentNullException.ThrowIfNull(versao);
        if (versao.IdModelo != Id) throw new InvalidOperationException("A versão é de outro modelo.");
        if (versao.LerIntegra() is null) throw new InvalidOperationException("A versão não confere com o hash gravado.");
        if (!GrupoDeAgentes.ConfereHash(versao.Hash, hashConfirmado))
            throw new InvalidOperationException("O hash confirmado não é o desta versão.");
        if (Estado == EstadoDoModeloDeMensagem.Ativo && IdVersaoAtiva == versao.Id)
            throw new InvalidOperationException("Esta versão já está ativa.");
        IdVersaoAtiva = versao.Id;
        NumeroDaVersaoAtiva = versao.Numero;
        HashAtivo = versao.Hash;
        IdDoAtivador = idDoAutor;
        AtivadoEm = quando.ToUniversalTime();
        Estado = EstadoDoModeloDeMensagem.Ativo;
        AtualizadoEm = AtivadoEm.Value;
    }

    // Nenhum pedido novo nem envio usa o modelo; pedidos já aprovados são cancelados na execução.
    public void Desativar(DateTimeOffset quando)
    {
        if (Estado != EstadoDoModeloDeMensagem.Ativo)
            throw new TransicaoInvalidaException("modelo de mensagem", Estado.ToString(), EstadoDoModeloDeMensagem.Desativado.ToString());
        Estado = EstadoDoModeloDeMensagem.Desativado;
        AtualizadoEm = quando.ToUniversalTime();
    }
}
