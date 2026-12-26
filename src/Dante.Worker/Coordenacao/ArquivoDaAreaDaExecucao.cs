using Dante.Application.Artefatos;
using Dante.Domain.Artefatos;
using Dante.Infrastructure.Artefatos;

namespace Dante.Worker.Coordenacao;

// Arquivo entregue por caminho ao entregar_artefato (#425, AD-109). Só o que está dentro de uma raiz da área da execução,
// sem link em nenhum ponto do caminho (nem a raiz, nem um diretório, nem o arquivo), sem diretório ou arquivo oculto
// (.git, .ssh, .env), fora dos caminhos protegidos da AD-29 (credentials.json, id_rsa, *.pem), arquivo comum com um único
// link físico (nem FIFO, nem socket, nem hard link), lido pelo kernel sem seguir links e dentro do maior tamanho da lista
// fechada. O conteúdo depois passa pelas mesmas regras do texto (tipo, UTF-8 e credenciais) no caso de uso. Recusa:
// ArgumentException com o motivo, sem caminho do host.
public static class ArquivoDaAreaDaExecucao
{
    public static byte[] Ler(string caminho, IReadOnlyList<string> raizes)
    {
        if (raizes.Count == 0) throw new ArgumentException("Esta etapa não tem área de arquivos; entregue o conteúdo como texto.");
        if (string.IsNullOrWhiteSpace(caminho) || caminho.Contains('\0') || caminho.Length > 1000)
            throw new ArgumentException("Caminho inválido.");
        foreach (var raiz in raizes)
        {
            var base_ = Path.GetFullPath(raiz);
            var pedido = Path.GetFullPath(caminho, base_);
            var relativo = Path.GetRelativePath(base_, pedido);
            if (relativo == "." || relativo.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relativo)) continue;
            return LerDentro(base_, relativo);
        }
        throw new ArgumentException("O caminho está fora da área desta execução.");
    }

    private static byte[] LerDentro(string raiz, string relativo)
    {
        var segmentos = relativo.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar,
            StringSplitOptions.RemoveEmptyEntries);
        if (segmentos.Any(s => s.StartsWith('.')))
            throw new ArgumentException("Arquivos e diretórios ocultos não são aceitos como artefato.");
        // A mesma política do envio (AD-29) na origem: credentials.json não entra com outro nome.
        if (CaminhosProtegidos.Parece(relativo))
            throw new ArgumentException("Arquivo protegido (credenciais ou configuração) não é aceito como artefato.");
        // Conferências pelo nome, só para dar o motivo certo; quem decide é a leitura confinada abaixo.
        if (new DirectoryInfo(raiz).LinkTarget is not null) throw new ArgumentException("Links não são aceitos como artefato.");
        var atual = raiz;
        for (var i = 0; i < segmentos.Length; i++)
        {
            atual = Path.Combine(atual, segmentos[i]);
            FileSystemInfo entrada = i < segmentos.Length - 1 ? new DirectoryInfo(atual) : new FileInfo(atual);
            if (entrada.LinkTarget is not null) throw new ArgumentException("Links não são aceitos como artefato.");
        }
        if (Directory.Exists(atual)) throw new ArgumentException("O caminho não é um arquivo.");
        byte[]? conteudo;
        // Pelo kernel, a partir da raiz aberta: sem link em nenhum componente, só arquivo comum (FIFO, socket e dispositivo
        // são recusados sem abrir para leitura, então nada bloqueia), um único link físico e o mesmo inode do início ao fim.
        try { conteudo = LeituraConfinadaDeArtefato.Ler(raiz, string.Join('/', segmentos), TiposDeArtefato.TamanhoMaximo); }
        catch (InvalidOperationException exception) { throw new ArgumentException(exception.Message); }
        if (conteudo is null) throw new ArgumentException("Arquivo não encontrado na área desta execução.");
        if (conteudo.LongLength > TiposDeArtefato.TamanhoMaximo)
            throw new ArgumentException("Arquivo acima do tamanho máximo de artefato.");
        return conteudo;
    }
}
