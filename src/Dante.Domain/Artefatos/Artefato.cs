using System.Text.RegularExpressions;
using Dante.Domain.Comum;
using Dante.Domain.Execucoes;

namespace Dante.Domain.Artefatos;

// Uma versão imutável de um artefato produzido numa execução (#425, AD-109): o que o agente entrega fora do Git
// (relatório, proposta, campanha, planilha em CSV). O artefato é o nome dentro da execução; cada entrega de conteúdo
// diferente da última versão vira a versão seguinte, e a mesma entrega repetida não cria nada. A linha guarda só os
// metadados (demanda, execução, etapa, sessão, versão do agente, dono, nome, tipo, tamanho e SHA-256); o conteúdo fica
// num diretório privado do host, endereçado pelo hash, e é conferido contra ele a cada leitura. Nada aqui muda depois
// de criado: o banco recusa UPDATE.
public sealed class Artefato : EntidadeBase
{
    public const int TamanhoMaximoDoNome = 100;
    public const int TamanhoDoHash = 64;

    // Nome simples, sem diretório: letras, números, ponto, hífen e sublinhado, começando por letra ou número.
    private static readonly Regex FormatoDoNome = new("^[A-Za-z0-9][A-Za-z0-9._-]{0,99}$", RegexOptions.CultureInvariant);
    private static readonly Regex FormatoDoHash = new("^[0-9a-f]{64}$", RegexOptions.CultureInvariant);

    // Materialização pelo provider.
    private Artefato()
    {
    }

    private Artefato(Execucao execucao, EtapaDaExecucao etapa, long numeroDaSessao, string nome, int numeroDaVersao,
        TipoDeArtefato tipo, long tamanho, string sha256, DateTimeOffset criadoEm)
    {
        IdExecucao = execucao.Id;
        IdEtapa = etapa.Id;
        IdDemanda = execucao.IdDemanda;
        IdVersaoDoAgente = etapa.IdVersaoDoAgente ?? execucao.IdVersaoDoAgente;
        NumeroDaSessao = numeroDaSessao;
        CanalDoDono = execucao.Canal;
        IdDoDono = execucao.IdDoUsuarioNoCanal;
        Nome = nome;
        NumeroDaVersao = numeroDaVersao;
        TipoDeMidia = tipo.TipoDeMidia;
        Tamanho = tamanho;
        Sha256 = sha256;
        CriadoEm = criadoEm.ToUniversalTime();
    }

    public Guid IdExecucao { get; private set; }
    public Guid IdEtapa { get; private set; }
    public Guid? IdDemanda { get; private set; }
    public Guid? IdVersaoDoAgente { get; private set; }
    // A sessão (S…) vinculada à etapa que entregou.
    public long NumeroDaSessao { get; private set; }
    public string CanalDoDono { get; private set; } = "";
    public long IdDoDono { get; private set; }
    public string Nome { get; private set; } = "";
    public int NumeroDaVersao { get; private set; }
    public string TipoDeMidia { get; private set; } = "";
    public long Tamanho { get; private set; }
    public string Sha256 { get; private set; } = "";
    public DateTimeOffset CriadoEm { get; private set; }

    public static bool NomeValido(string? nome) => RecusaDoNome(nome) is null;

    // Por que o nome não serve, ou nulo. O nome é gravado e exibido ao dono e vira o nome do documento enviado: além da forma
    // e da lista fechada de tipos, não pode trazer uma credencial reconhecida (AD-145). A mensagem nunca repete o nome. Os
    // nomes de arquivo protegidos do host (AD-29) são conferidos pela Application antes de guardar.
    public static string? RecusaDoNome(string? nome)
    {
        if (string.IsNullOrEmpty(nome) || !FormatoDoNome.IsMatch(nome) || nome.Contains("..", StringComparison.Ordinal))
            return "nome inválido (até 100 caracteres entre letras, números, . _ -, sem diretório).";
        if (TiposDeArtefato.DoNome(nome) is null)
            return "tipo não aceito; use " + string.Join(", ", TiposDeArtefato.Aceitos.Select(t => t.Extensao)) + ".";
        if (InspecaoDeCredenciais.EmTexto(nome) is not null)
            return "o nome parece conter uma credencial; escolha outro nome.";
        return null;
    }

    public static bool HashValido(string? sha256) => sha256 is not null && FormatoDoHash.IsMatch(sha256);

    // A versão desta entrega, ou nula quando o conteúdo é o da última versão (entrega repetida). ultima: a versão mais
    // recente do mesmo nome na mesma execução, lida sob a posse da etapa. Só a etapa em execução, da própria execução e com
    // a sessão informada vinculada a ela, entrega.
    public static Artefato? Entregar(Execucao execucao, EtapaDaExecucao etapa, Guid? idSessaoDaEtapa, long numeroDaSessao,
        Guid idSessao, string nome, long tamanho, string sha256, Artefato? ultima, DateTimeOffset quando)
    {
        ArgumentNullException.ThrowIfNull(execucao);
        ArgumentNullException.ThrowIfNull(etapa);
        if (etapa.IdExecucao != execucao.Id) throw new InvalidOperationException("A etapa não é desta execução.");
        if (execucao.Terminal || etapa.Estado != EstadoDaEtapa.EmExecucao)
            throw new InvalidOperationException("A etapa não está em execução; o artefato não é aceito.");
        if (numeroDaSessao < 1 || idSessaoDaEtapa is null || idSessaoDaEtapa != idSessao)
            throw new InvalidOperationException("A sessão não está vinculada a esta etapa.");
        if (RecusaDoNome(nome) is { } recusa) throw new ArgumentException("Artefato recusado: " + recusa);
        if (!HashValido(sha256)) throw new ArgumentException("SHA-256 inválido.");
        var tipo = TiposDeArtefato.DoNome(nome)!;
        if (tamanho < 1 || tamanho > tipo.TamanhoMaximo) throw new ArgumentException("Tamanho do artefato fora do limite do tipo.");
        if (ultima is not null)
        {
            if (ultima.IdExecucao != execucao.Id || !string.Equals(ultima.Nome, nome, StringComparison.Ordinal))
                throw new InvalidOperationException("A última versão informada é de outro artefato.");
            if (ultima.Sha256 == sha256) return null;
        }
        return new Artefato(execucao, etapa, numeroDaSessao, nome, (ultima?.NumeroDaVersao ?? 0) + 1, tipo, tamanho, sha256,
            quando);
    }

    public bool MesmoDono(string canal, long idDoDono) =>
        string.Equals(CanalDoDono, canal, StringComparison.Ordinal) && IdDoDono == idDoDono;
}
