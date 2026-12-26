using Dante.Application.Contextos;
using Dante.Application.Grupos;

namespace Dante.Application.Execucoes;

// Pedido de uma tarefa a um grupo (#308): a resolução do grupo (versão ativa e versão atual de cada participante, já
// conferidas), o objetivo bruto (redigido antes de qualquer gravação; o bruto nunca é persistido), o contexto de
// repositório e a origem. Número já reservado; a chave deduplica a mensagem da interface.
public sealed record NovoRoteiroDto(ResolucaoDeGrupoDto Grupo, string Objetivo, JobExecutionContext Contexto, long Numero,
    string Canal, long IdDoUsuarioNoCanal, string ChaveDeDeduplicacao, bool AguardarClaim = false,
    OrigemNaEsteira? Origem = null);

// A autorização prévia e a Issue sob as quais a esteira cria o roteiro (#369, AD-97), gravadas na mesma transação dele.
// Prioridade: a posição da Issue na política, a mesma da OrdemDaEsteira (#500, AD-166), gravada no evento de criação da execução.
// Devolucao: a vez é a correção de uma PR devolvida pela revisão humana (#240, AD-165); o vínculo nasce com a PR e a mesma branch.
public sealed record OrigemNaEsteira(Guid IdAutorizacao, int Issue, int Tentativa = 1, int? Prioridade = null,
    DevolucaoDaPrDto? Devolucao = null);

// A PR que a revisão devolveu e a revisão que a devolveu (o ID no provedor), gravadas no evento de criação da execução.
public sealed record DevolucaoDaPrDto(int PullRequest, long IdDaRevisao);
