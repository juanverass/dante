using System.Text.RegularExpressions;
using Dante.Domain.Comum;
using Dante.Domain.Execucoes;
using Dante.Domain.Grupos;

namespace Dante.Domain.Catalogo;

// Procedimento reutilizável do catálogo (AD-115), só com instruções. A identidade (nome único, minúsculo e imutável)
// fica separada do conteúdo, que vive em versões imutáveis com hash, como no grupo de agentes (AD-69): importar conteúdo
// novo cria a próxima versão, e só a versão ativada por decisão humana vinculada ao hash chega a uma sessão. Desativar
// impede sessões novas; voltar exige ativar de novo pelo hash.
public sealed class Skill : EntidadeBase
{
    public const int TamanhoMaximoDoNome = 64;

    private static readonly Regex FormatoDoNome = new("^[a-z][a-z0-9-]{1,63}$", RegexOptions.CultureInvariant);

    private Skill()
    {
    }

    public Skill(string nome, long idDoCriador, DateTimeOffset criadaEm)
    {
        ValidarNome(nome);
        Nome = nome;
        IdDoCriador = idDoCriador;
        CriadaEm = criadaEm;
        AtualizadaEm = criadaEm;
    }

    public string Nome { get; private set; } = "";
    public EstadoDaSkill Estado { get; private set; } = EstadoDaSkill.Inativa;
    // Última versão criada.
    public Guid? IdVersaoAtual { get; private set; }
    public int NumeroDaVersaoAtual { get; private set; }
    // Versão liberada por decisão humana; nula até a primeira ativação. Desativar não a apaga, só a tira das sessões.
    public Guid? IdVersaoAtiva { get; private set; }
    public int? NumeroDaVersaoAtiva { get; private set; }
    public long IdDoCriador { get; private set; }
    public DateTimeOffset CriadaEm { get; private set; }
    public DateTimeOffset AtualizadaEm { get; private set; }

    // Pode chegar a uma sessão nova: ativa e com versão ativada.
    public bool Disponivel => Estado == EstadoDaSkill.Ativa && IdVersaoAtiva is not null;

    // O nome é gravado e aparece na lista curta das sessões: além do formato, não pode parecer credencial para a
    // InspecaoDeCredenciais (AD-145), a mesma regra do conteúdo, sem expressão própria.
    public static bool NomeValido(string? nome) =>
        nome is not null && FormatoDoNome.IsMatch(nome) && InspecaoDeCredenciais.EmTexto(nome) is null;

    // As mensagens nunca repetem o nome recusado.
    public static void ValidarNome(string? nome)
    {
        if (nome is not null && InspecaoDeCredenciais.EmTexto(nome) is not null)
            throw new ArgumentException(
                "Possível credencial no nome da skill. Credenciais nunca entram em skills; escolha outro nome.", nameof(nome));
        if (!NomeValido(nome))
            throw new ArgumentException(
                $"Nome de skill inválido: use de 2 a {TamanhoMaximoDoNome} caracteres minúsculos (letras, números e -), " +
                "começando por letra.", nameof(nome));
    }

    public VersaoDaSkill NovaVersao(ConteudoDaSkill conteudo, long idDoAutor, DateTimeOffset quando)
    {
        ArgumentNullException.ThrowIfNull(conteudo);
        if (conteudo.Nome != Nome) throw new InvalidOperationException($"O conteúdo é da skill {conteudo.Nome}, não de {Nome}.");
        var versao = new VersaoDaSkill(this, NumeroDaVersaoAtual + 1, conteudo, idDoAutor, quando);
        IdVersaoAtual = versao.Id;
        NumeroDaVersaoAtual = versao.Numero;
        AtualizadaEm = quando;
        return versao;
    }

    // Mesma regra da AD-69: quem ativa confirma o hash que viu (inteiro ou prefixo de ao menos 12 caracteres) e uma versão
    // adulterada nunca é ativada. Ativar a versão que já está ativa só é aceito numa skill desativada, para reativá-la.
    public AtivacaoDeVersaoDaSkill Ativar(VersaoDaSkill versao, string hashConfirmado, long idDoAutor, DateTimeOffset quando)
    {
        ArgumentNullException.ThrowIfNull(versao);
        if (versao.IdSkill != Id) throw new InvalidOperationException("A versão é de outra skill.");
        if (!versao.IntegraPara(Nome)) throw new InvalidOperationException("A versão não confere com o hash gravado.");
        if (!GrupoDeAgentes.ConfereHash(versao.HashDoConteudo, hashConfirmado))
            throw new InvalidOperationException("O hash confirmado não é o desta versão.");
        if (Estado == EstadoDaSkill.Ativa && IdVersaoAtiva == versao.Id)
            throw new InvalidOperationException("Esta versão já está ativa.");
        var ativacao = new AtivacaoDeVersaoDaSkill(versao, idDoAutor, quando);
        IdVersaoAtiva = versao.Id;
        NumeroDaVersaoAtiva = versao.Numero;
        Estado = EstadoDaSkill.Ativa;
        AtualizadaEm = quando;
        return ativacao;
    }

    // Nenhuma sessão nova recebe a skill; a versão ativa fica registrada.
    public void Desativar(DateTimeOffset quando)
    {
        if (Estado != EstadoDaSkill.Ativa)
            throw new TransicaoInvalidaException("skill", Estado.ToString(), EstadoDaSkill.Desativada.ToString());
        Estado = EstadoDaSkill.Desativada;
        AtualizadaEm = quando;
    }
}
