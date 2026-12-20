using System.Text.RegularExpressions;
using Dante.Domain.Comum;
using Dante.Domain.Execucoes;

namespace Dante.Domain.Demandas;

// Unidade de trabalho própria do D.A.N.T.E. (AD-103), independente de repositório Git: zero ou mais aliases de repositório,
// as equipes (grupos de agentes, por nome) e os agentes (por handle) que recebem as suas demandas, e o vínculo opcional
// com um espaço/projeto do Brain, só por Id. O nome evita confusão com o Projeto do Brain e com o alias de repositório.
// A chave é única entre todos os projetos, arquivados inclusive, e imutável; o dono é a identidade de canal que criou.
public sealed class ProjetoOperacional : EntidadeBase
{
    public const int TamanhoMaximoDaChave = 31;
    public const int TamanhoMaximoDoNome = 120;
    public const int MaximoDeItensPorLista = 50;

    private static readonly Regex FormatoDaChave = new("^[a-z][a-z0-9-]{1,30}$", RegexOptions.CultureInvariant);
    private static readonly Regex FormatoDoAlias = new("^@[a-z][a-z0-9_]*$", RegexOptions.CultureInvariant);
    // Mesmo formato do nome de grupo e do handle de agente (AD-68, AD-69).
    private static readonly Regex FormatoDoParticipante = new("^[a-z][a-z0-9-]{1,30}$", RegexOptions.CultureInvariant);

    private ProjetoOperacional()
    {
    }

    public ProjetoOperacional(string chave, string nome, string canalDoDono, long idDoDono,
        IEnumerable<string>? aliasesDeRepositorio, IEnumerable<string>? grupos, IEnumerable<string>? agentes,
        Guid? idEspacoDoBrain, Guid? idProjetoDoBrain, DateTimeOffset criadoEm)
    {
        if (!ChaveValida(chave))
            throw new ArgumentException(
                "Chave de projeto inválida: use de 2 a 31 caracteres minúsculos (letras, números e -), começando por letra.",
                nameof(chave));
        if (string.IsNullOrWhiteSpace(canalDoDono) || canalDoDono.Length > Execucao.TamanhoMaximoDoCanal)
            throw new ArgumentException("Canal do dono inválido.", nameof(canalDoDono));
        if (idEspacoDoBrain == Guid.Empty || idProjetoDoBrain == Guid.Empty)
            throw new ArgumentException("Id do Brain inválido.", nameof(idEspacoDoBrain));
        // O Projeto do Brain vive dentro de um espaço: sem o espaço, o vínculo não se resolve.
        if (idProjetoDoBrain is not null && idEspacoDoBrain is null)
            throw new ArgumentException("O projeto do Brain exige o espaço do Brain.", nameof(idProjetoDoBrain));
        Chave = chave;
        Nome = TextoObrigatorio(nome, TamanhoMaximoDoNome, "Nome do projeto", nameof(nome));
        CanalDoDono = canalDoDono;
        IdDoDono = idDoDono;
        AliasesDeRepositorio = Lista(aliasesDeRepositorio, FormatoDoAlias, "Alias de repositório inválido", nameof(aliasesDeRepositorio));
        Grupos = Lista(grupos, FormatoDoParticipante, "Nome de grupo inválido", nameof(grupos));
        Agentes = Lista(agentes, FormatoDoParticipante, "Handle de agente inválido", nameof(agentes));
        // Sem participante não há a quem entregar uma demanda.
        if (Grupos.Length == 0 && Agentes.Length == 0)
            throw new ArgumentException("O projeto precisa de ao menos um grupo ou agente participante.", nameof(grupos));
        IdEspacoDoBrain = idEspacoDoBrain;
        IdProjetoDoBrain = idProjetoDoBrain;
        // Em UTC: timestamp with time zone só aceita deslocamento zero.
        CriadoEm = criadoEm.ToUniversalTime();
        AtualizadoEm = CriadoEm;
    }

    public string Chave { get; private set; } = "";
    public string Nome { get; private set; } = "";
    public EstadoDoProjetoOperacional Estado { get; private set; } = EstadoDoProjetoOperacional.Ativo;
    public string CanalDoDono { get; private set; } = "";
    public long IdDoDono { get; private set; }
    public string[] AliasesDeRepositorio { get; private set; } = [];
    public string[] Grupos { get; private set; } = [];
    public string[] Agentes { get; private set; } = [];
    public Guid? IdEspacoDoBrain { get; private set; }
    public Guid? IdProjetoDoBrain { get; private set; }
    public DateTimeOffset CriadoEm { get; private set; }
    public DateTimeOffset AtualizadoEm { get; private set; }

    public bool AceitaDemandas => Estado == EstadoDoProjetoOperacional.Ativo;

    public static bool ChaveValida(string? chave) => chave is not null && FormatoDaChave.IsMatch(chave);

    public bool MesmoDono(string canal, long id) => CanalDoDono == canal && IdDoDono == id;

    public bool Participa(TipoDeDestinatario tipo, string? nome) => nome is not null && tipo switch
    {
        TipoDeDestinatario.Agente => Agentes.Contains(nome, StringComparer.Ordinal),
        TipoDeDestinatario.Grupo => Grupos.Contains(nome, StringComparer.Ordinal),
        _ => false
    };

    // As demandas abertas são conferidas pela Application e pelo banco: arquivar não abandona trabalho em andamento.
    public void Arquivar(DateTimeOffset quando)
    {
        if (Estado != EstadoDoProjetoOperacional.Ativo)
            throw new TransicaoInvalidaException("projeto", Estado.ToString(), nameof(EstadoDoProjetoOperacional.Arquivado));
        Estado = EstadoDoProjetoOperacional.Arquivado;
        AtualizadoEm = quando.ToUniversalTime();
    }

    private static string[] Lista(IEnumerable<string>? itens, Regex formato, string erro, string parametro)
    {
        var lista = (itens ?? []).Select(item => item?.Trim() ?? "").ToArray();
        foreach (var item in lista)
            if (!formato.IsMatch(item)) throw new ArgumentException($"{erro}: {item}.", parametro);
        if (lista.Length > MaximoDeItensPorLista)
            throw new ArgumentException($"No máximo {MaximoDeItensPorLista} itens por lista.", parametro);
        if (lista.Distinct(StringComparer.Ordinal).Count() != lista.Length)
            throw new ArgumentException($"{erro}: item repetido.", parametro);
        return [.. lista.Order(StringComparer.Ordinal)];
    }

    internal static string TextoObrigatorio(string? valor, int tamanhoMaximo, string campo, string parametro)
    {
        if (string.IsNullOrWhiteSpace(valor)) throw new ArgumentException($"{campo} é obrigatório.", parametro);
        var texto = valor.Trim();
        if (texto.Length > tamanhoMaximo)
            throw new ArgumentException($"{campo} passa de {tamanhoMaximo} caracteres.", parametro);
        return texto;
    }
}
