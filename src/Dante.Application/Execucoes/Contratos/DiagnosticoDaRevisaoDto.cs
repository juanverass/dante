namespace Dante.Application.Execucoes;

// Por que uma revisão terminou sem veredito (#369, AD-95), pelo que o Worker observou.
public enum CausaDaRevisaoSemVeredito
{
    // O canal do dante_coordenacao nunca foi autenticado: o agente não tinha a ferramenta.
    CanalNaoConectou,
    // A ferramenta respondeu, e o agente não chamou entregar_resultado.
    NaoChamou,
    // O agente chamou entregar_resultado, e nenhuma chamada registrou veredito.
    ChamadaRecusada
}

// Diagnóstico estruturado de uma revisão sem veredito: só contagens, a causa e o hash do artefato revisado. Nenhum texto
// do agente, argumento de ferramenta, comando, caminho ou variável de ambiente entra aqui, nem cortado ou redigido.
public sealed record DiagnosticoDaRevisaoDto(string HashDoArtefato, int Rodada, CausaDaRevisaoSemVeredito Causa, int Turnos,
    int ConsultasDeEstado, int EntregasTentadas, int EntregasRecusadas, int Comandos, int OutrasFerramentas,
    int AprovacoesNegadas, int CaracteresDaUltimaMensagem);

// O que o canal do dante_coordenacao viu numa sessão de revisão, em memória e só com contagens. O orquestrador cria um
// por revisão e o entrega no escopo; quem atende o canal preenche. Não sai do Worker nem chega ao agente.
public sealed class RegistroDoCanalDaRevisao
{
    private int autenticado;
    private int consultas;
    private int entregas;
    private int recusadas;

    public bool Autenticado => Volatile.Read(ref autenticado) != 0;
    public int ConsultasDeEstado => Volatile.Read(ref consultas);
    public int EntregasTentadas => Volatile.Read(ref entregas);
    public int EntregasRecusadas => Volatile.Read(ref recusadas);

    public void Autenticar() => Volatile.Write(ref autenticado, 1);

    public void Contar(bool entrega, bool recusada)
    {
        Interlocked.Increment(ref entrega ? ref entregas : ref consultas);
        if (entrega && recusada) Interlocked.Increment(ref recusadas);
    }
}
