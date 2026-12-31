using Dante.Domain.Agentes;

namespace Dante.Application.SegurancaDoBrain;

// Escopo de memória de uma sessão sem mensagem do Telegram: identidade do dono da raiz, acesso a um único espaço/projeto do
// Brain, sem confidencial nem secreto, e a concessão da versão.
public sealed record MemoriaDaSessaoDto(IdentidadeDoBrain Identidade, AcessoAoBrain Acesso, EscopoDeMemoria Concessao,
    string Espaco, string Projeto, OrigemDaMemoriaDto Origem)
{
    public bool PermiteCaptura => Concessao == EscopoDeMemoria.LeituraECaptura;
}
