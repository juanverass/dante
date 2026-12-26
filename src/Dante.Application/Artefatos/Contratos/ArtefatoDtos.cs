namespace Dante.Application.Artefatos;

// Uma versão de artefato como o dono a vê (#425, AD-109). Execucao é o código E…; Sessao, o número da sessão (S…) que
// entregou.
public sealed record ArtefatoDto(string Execucao, string Nome, int Versao, string TipoDeMidia, long Tamanho, string Sha256,
    long Sessao, DateTimeOffset CriadoEm);

// Resposta da ferramenta entregar_artefato: Nova falso quando o conteúdo era o da última versão.
public sealed record ArtefatoEntregueDto(string Execucao, string Nome, int Versao, string Sha256, long Tamanho, bool Nova);

// Conteúdo conferido contra o hash registrado.
public sealed record ConteudoDoArtefatoDto(ArtefatoDto Artefato, byte[] Conteudo);

// Linhas de uma comparação de texto: "  " igual, "- " só em De, "+ " só em Para, "@ " um trecho de linhas iguais omitido.
// Iguais: nenhuma linha difere, decidido sobre a diferença inteira, antes do corte. MesmoConteudo: os bytes são os mesmos
// (Iguais sem MesmoConteudo é diferença só nos fins de linha). Cortada no limite de linhas.
public sealed record ComparacaoDeArtefatoDto(ArtefatoDto De, ArtefatoDto Para, IReadOnlyList<string> Linhas, bool Iguais,
    bool MesmoConteudo, bool Cortada);

// Resultado da limpeza administrativa: o que foi (ou, sem aplicar, seria) apagado.
public sealed record LimpezaDeArtefatosDto(int Versoes, int Conteudos, bool Aplicada);
