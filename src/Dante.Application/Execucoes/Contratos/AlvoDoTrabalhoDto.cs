using Dante.Domain.Execucoes;

namespace Dante.Application.Execucoes;

// A execução e a etapa que um trabalho AvancarExecucao avança, no momento da avaliação.
// IdDemanda (#406, AD-108): a demanda de que a execução é uma tentativa; o executor monta o pedido dela a partir do banco.
public sealed record AlvoDoTrabalhoDto(Guid IdExecucao, long NumeroDaExecucao, string Codigo, TipoDeExecucao Tipo,
    EstadoDaExecucao Estado, string Canal, long IdDoUsuarioNoCanal, Guid IdEtapa, int NumeroDaEtapa,
    EstadoDaEtapa EstadoDaEtapa, bool Escrita, PoliticaDeRetomada PoliticaDeRetomada, int Tentativa, Guid? IdDemanda = null);
