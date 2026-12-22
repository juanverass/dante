using Dante.Application.Comum;

namespace Dante.Application.Execucoes;

// Confirma as alterações dos repositories do ledger (AD-66), que vivem num contexto próprio, separado do Brain.
// Conflito de xmin ou de chave única vira ConflitoDeConcorrenciaException, como no IUnitOfWork do Brain.
public interface IUnitOfWorkDaOrquestracao : IUnitOfWork
{
    // Depois de uma operação recusada: tira do escopo tudo que ela preparou (inclusões, alterações, inclusive as feitas só
    // em memória numa entidade rastreada, e remoções pendentes), sem gravar nada. A próxima gravação do mesmo escopo não leva o resto da recusada, e uma releitura traz o
    // que está no banco.
    void DescartarAlteracoesPendentes();
}
