using System.Text.RegularExpressions;
using Dante.Domain.Comum;
using Dante.Domain.Execucoes;
using Dante.Domain.Grupos;

namespace Dante.Domain.Automacao;

// Trabalho recorrente cadastrado (AD-118). A identidade (nome único, minúsculo, imutável e nunca reutilizado) fica
// separada do comportamento, que vive em versões imutáveis com hash, como no grupo de agentes (AD-69): editar cria a
// próxima versão, e só a versão ativada por decisão humana vinculada ao hash vale para disparos. Enquanto a versão nova
// não é ativada, a ativa continua a anterior (ou nenhuma). Disparar é da #427; aqui nada é disparado.
public sealed class Rotina : EntidadeBase
{
    public const int TamanhoMaximoDoNome = 31;

    private static readonly Regex FormatoDoNome = new("^[a-z][a-z0-9-]{1,30}$", RegexOptions.CultureInvariant);

    private Rotina()
    {
    }

    public Rotina(string nome, long idDoCriador, DateTimeOffset criadaEm)
    {
        ValidarNome(nome);
        Nome = nome;
        IdDoCriador = idDoCriador;
        CriadaEm = criadaEm;
        AtualizadaEm = criadaEm;
    }

    public string Nome { get; private set; } = "";
    public EstadoDaRotina Estado { get; private set; } = EstadoDaRotina.Inativa;
    // Última versão criada.
    public Guid? IdVersaoAtual { get; private set; }
    public int NumeroDaVersaoAtual { get; private set; }
    // Versão liberada por decisão humana; nula até a primeira ativação.
    public Guid? IdVersaoAtiva { get; private set; }
    public int? NumeroDaVersaoAtiva { get; private set; }
    public long IdDoCriador { get; private set; }
    public DateTimeOffset CriadaEm { get; private set; }
    public DateTimeOffset AtualizadaEm { get; private set; }

    // Pode ser disparada: ativa e com versão ativada.
    public bool Disparavel => Estado == EstadoDaRotina.Ativa && IdVersaoAtiva is not null;

    public static bool NomeValido(string? nome) => nome is not null && FormatoDoNome.IsMatch(nome);

    public static void ValidarNome(string? nome)
    {
        if (!NomeValido(nome))
            throw new ArgumentException(
                "Nome de rotina inválido: use de 2 a 31 caracteres minúsculos (letras, números e -), começando por letra.",
                nameof(nome));
    }

    public VersaoDaRotina NovaVersao(ConfiguracaoDaRotina configuracao, long idDoAutor, DateTimeOffset quando)
    {
        ArgumentNullException.ThrowIfNull(configuracao);
        if (Estado == EstadoDaRotina.Arquivada) throw new InvalidOperationException("Rotina arquivada não recebe versões.");
        var versao = new VersaoDaRotina(this, NumeroDaVersaoAtual + 1, configuracao, idDoAutor, quando);
        IdVersaoAtual = versao.Id;
        NumeroDaVersaoAtual = versao.Numero;
        AtualizadaEm = quando;
        return versao;
    }

    // Mesma regra da AD-69: quem ativa confirma o hash que viu (inteiro ou prefixo de ao menos 12 caracteres), uma versão
    // adulterada nunca é ativada e reativar a versão ativa é recusado. Uma versão com a validade já encerrada também não.
    // A primeira ativação torna a rotina Ativa; numa rotina pausada, trocar a versão não a retoma.
    public AtivacaoDeVersaoDaRotina Ativar(VersaoDaRotina versao, string hashConfirmado, long idDoAutor, DateTimeOffset quando)
    {
        ArgumentNullException.ThrowIfNull(versao);
        if (Estado == EstadoDaRotina.Arquivada) throw new InvalidOperationException("Rotina arquivada não é ativada.");
        if (versao.IdRotina != Id) throw new InvalidOperationException("A versão é de outra rotina.");
        if (versao.Ler() is not { } configuracao || !versao.Integra)
            throw new InvalidOperationException("A versão não confere com o hash gravado.");
        if (!GrupoDeAgentes.ConfereHash(versao.HashDaConfiguracao, hashConfirmado))
            throw new InvalidOperationException("O hash confirmado não é o desta versão.");
        if (IdVersaoAtiva == versao.Id) throw new InvalidOperationException("Esta versão já está ativa.");
        if (configuracao.Limites.ValidaAte is { } fim && fim <= quando)
            throw new InvalidOperationException("A validade desta versão já terminou.");
        var ativacao = new AtivacaoDeVersaoDaRotina(versao, idDoAutor, quando);
        IdVersaoAtiva = versao.Id;
        NumeroDaVersaoAtiva = versao.Numero;
        if (Estado == EstadoDaRotina.Inativa) Estado = EstadoDaRotina.Ativa;
        AtualizadaEm = quando;
        return ativacao;
    }

    // Nada novo é disparado de uma rotina pausada; o que já começou segue até o fim.
    public void Pausar(DateTimeOffset quando) => Transitar(EstadoDaRotina.Ativa, EstadoDaRotina.Pausada, quando);

    public void Retomar(DateTimeOffset quando) => Transitar(EstadoDaRotina.Pausada, EstadoDaRotina.Ativa, quando);

    public void Arquivar(DateTimeOffset quando)
    {
        if (Estado == EstadoDaRotina.Arquivada)
            throw new TransicaoInvalidaException("rotina", Estado.ToString(), EstadoDaRotina.Arquivada.ToString());
        Estado = EstadoDaRotina.Arquivada;
        AtualizadaEm = quando;
    }

    private void Transitar(EstadoDaRotina de, EstadoDaRotina para, DateTimeOffset quando)
    {
        if (Estado != de) throw new TransicaoInvalidaException("rotina", Estado.ToString(), para.ToString());
        Estado = para;
        AtualizadaEm = quando;
    }
}
