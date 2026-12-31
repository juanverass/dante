using Dante.Application.Uso;
using Dante.Domain.Agentes;

namespace Dante.Application.Execucoes;

// Espera de uma conta cuja credencial o provider recusou (#511, AD-168). Motivo: o que a fila grava no trabalho que recebeu a recusa
// (começa com AguardandoRenovacao, então a esteira e o painel mostram a espera, como na AD-141); DisponivelEm: a próxima conferência.
// AvisoAoDono: preenchido uma vez só, na recusa que passou do limite configurado; nulo nas demais.
public sealed record EsperaPorCredencialDto(string Motivo, DateTimeOffset DisponivelEm, int Recusas, string? AvisoAoDono);

// Recusa de credencial pelo provider (#511, AD-168): HTTP 401, authentication_failed ou "OAuth token revoked" numa sessão da conta.
// * A recusa é da sessão que a recebeu: quem a registra é o passo dessa sessão, e só o desfecho dele muda. As sessões abertas ao
//   mesmo tempo seguem até o fim; a conta só deixa de admitir sessões novas.
// * Espera, não falha: a conta fica fechada até a próxima conferência, sempre no mesmo intervalo da espera por credencial de hoje
//   (Reconsulta). Um login do host com outra marca (ICredencialDoAgente.MarcaDoLogin: renovado, ou um login novo, também do Codex,
//   que não tem vencimento legível) reabre a conta na hora, em qualquer admissão, sem depender de leitura nenhuma no provider.
// * Liberação só pela admissão de teste ou pela renovação: a marca da credencial é da admissão (a vaga devolvida pela OcuparAsync),
//   tomada sob o gate na conferência, nunca na abertura da sessão. Na conferência, antes do limite de recusas, uma admissão passa como
//   teste e as demais esperam a seguinte; só um turno concluído numa sessão dessa admissão (ou de uma admitida depois da renovação)
//   reabre a conta. Uma admissão anterior à recusa, mesmo que abra a sessão depois dela, conclui com sucesso para si, não para a conta.
// * Recusas seguidas além de OpcoesDaConta.RecusasDeCredencialAteOAviso avisam o dono uma vez e mantêm a espera sem abrir sessão: a
//   conferência continua no mesmo intervalo, mas só relê a conta no host, sem sessão (a marca do login e a leitura da cota, que usa o
//   login da CLI). Login trocado reabre a conta; sem marca disponível, a leitura aceita depois de uma leitura recusada deixa uma
//   admissão passar como teste. Toda leitura da conta conta como recusada, não só a da conferência: a da cota na admissão
//   (conferirCota), a do reset e a da renovação também, então a recusa vista antes da conferência não se perde. Leitura que não
//   decide (falha comum, sem suporte) não muda nada. A leitura de cota da admissão que não passa durante a espera mantém o motivo
//   da espera (não o da cota), com a conferência vencida contada como recusada; só a cota saturada, limite real, fala por si. A
//   leitura só conta para a recusa em vigor quando começou depois dela (a geração do início): cada recusa nova invalida a anotação.
// * A marca do login é lida fora do gate, mas só vale para a geração em que foi lida: uma recusa registrada durante a leitura (com o
//   login que o host tem agora) faz dela uma marca antiga, que não reabre a conta nem recomeça a contagem; a leitura é refeita.
// * Uma conferência que espera uma leitura revalida a espera sob o gate na volta: uma recusa registrada durante a leitura (outro
//   objeto ou a mesma credencial somando) é posterior a ela, e a admissão espera a conferência da nova.
// * A renovação da AD-141 não muda: a conferência da credencial recusada vem depois da reserva da escrita, então a renovação
//   preventiva perto do vencimento acontece como sempre, e o login renovado reabre a conta. A espera da reserva da escrita (renovação
//   frustrada, adiada ou esperando as escritas) continua com as proteções da AD-141, mas mostra o diagnóstico da recusa com o prazo
//   efetivo (o maior entre o dela e a conferência da recusa) e o motivo do host ao fim.
// Nada aqui guarda nem mostra o token: só a conta, a sessão, os instantes e o vencimento do arquivo.
public sealed partial class ControleDeContas
{
    // Propriedade, não campo: a ordem de inicialização dos campos estáticos entre arquivos de uma classe parcial não é garantida.
    internal static TimeSpan ConferenciaDaCredencialRecusada => Reconsulta;

    private readonly Dictionary<AgentKind, CredencialRecusada> credenciaisRecusadas = [];
    // Contador de recusas da conta, nunca zerado: a marca de cada admissão, para saber se ela veio depois da última recusa.
    private readonly Dictionary<AgentKind, long> geracoesDaCredencial = [];

    private sealed class CredencialRecusada(AgentKind conta, string sessao, DateTimeOffset em, string? login)
    {
        public AgentKind Conta { get; } = conta;
        public string Sessao { get; set; } = sessao;
        public DateTimeOffset Em { get; set; } = em;
        // A marca do login do host quando a recusa chegou (nunca o token): outra marca é login novo.
        public string? Login { get; } = login;
        public DateTimeOffset ProximaConferencia { get; set; }
        public int Recusas { get; set; }
        public bool Avisado { get; set; }
        // A geração desta recusa: só uma admissão com marca igual ou maior a libera.
        public long Geracao { get; set; }
        // A geração em que uma leitura da conta no host, iniciada depois desta recusa e do último teste, foi recusada (então uma
        // leitura aceita é mudança). Só vale igual a Geracao: cada recusa nova a invalida.
        public long? LeituraRecusadaNaGeracao { get; set; }
        public bool LeituraRecusada => LeituraRecusadaNaGeracao == Geracao;
    }

    // A sessão (o S… do ledger, ou o identificador do D.A.N.T.E. quando não há) recebeu a recusa: a conta passa a esperar. Uma recusa
    // com a mesma credencial do host da anterior soma; com outra credencial, a contagem recomeça.
    public EsperaPorCredencialDto RegistrarRecusaDeCredencial(AgentKind conta, string sessao)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessao);
        var (login, lida) = MarcaDoLoginNaGeracao(conta);
        var limite = opcoes[conta].RecusasDeCredencialAteOAviso;
        lock (gate)
        {
            var agora = relogio.GetUtcNow();
            credenciaisRecusadas.TryGetValue(conta, out var recusa);
            // Uma recusa registrada depois da leitura da marca já leu o login do host depois desta: a marca lida aqui pode ser
            // antiga, e não é ela que diz que a credencial mudou. Soma na espera em vigor.
            if (recusa is not null && geracoesDaCredencial.GetValueOrDefault(conta) != lida) login = recusa.Login;
            if (recusa is null || recusa.Login != login)
                credenciaisRecusadas[conta] = recusa = new CredencialRecusada(conta, sessao, agora, login);
            recusa.Sessao = sessao;
            recusa.Em = agora;
            recusa.Recusas++;
            recusa.Geracao = geracoesDaCredencial[conta] = geracoesDaCredencial.GetValueOrDefault(conta) + 1;
            // Uma leitura recusada antes desta recusa não é evidência sobre ela.
            recusa.LeituraRecusadaNaGeracao = null;
            recusa.ProximaConferencia = agora + ConferenciaDaCredencialRecusada;
            string? aviso = null;
            if (recusa.Recusas > limite && !recusa.Avisado)
            {
                recusa.Avisado = true;
                aviso = AvisoDeRecusasSeguidas(conta, recusa);
            }
            return new EsperaPorCredencialDto(MotivoDaCredencialRecusada(conta, recusa, limite),
                Limitada(recusa.ProximaConferencia), recusa.Recusas, aviso);
        }
    }

    // Sem controle de contas no Worker: a mesma espera, sem memória da conta (cada recusa é a primeira e volta na conferência).
    public static EsperaPorCredencialDto EsperaSemControle(AgentKind conta, string sessao, DateTimeOffset agora)
    {
        var recusa = new CredencialRecusada(conta, sessao, agora, null)
        {
            Recusas = 1, ProximaConferencia = agora + ConferenciaDaCredencialRecusada
        };
        return new EsperaPorCredencialDto(MotivoDaCredencialRecusada(conta, recusa, int.MaxValue), recusa.ProximaConferencia, 1, null);
    }

    // A geração da credencial da conta agora (quantas recusas já houve).
    public long MarcaDaCredencial(AgentKind conta)
    {
        lock (gate) return geracoesDaCredencial.GetValueOrDefault(conta);
    }

    // A marca da credencial da admissão (a vaga devolvida pela OcuparAsync desta conta), tomada na conferência dela; nula para outra
    // coisa. É esta que o passo informa em CredencialAceita, por mais que demore entre a admissão e a abertura da sessão.
    public long? MarcaDaAdmissao(AgentKind conta, IDisposable? admissao) =>
        admissao is Vaga vaga && vaga.Conta == conta ? vaga.MarcaDaCredencial : null;

    // Um turno concluído numa sessão da conta admitida com esta marca. Só libera a espera quando a admissão é posterior à última
    // recusa: a de teste da conferência, ou uma admitida depois da renovação. Uma admissão anterior à recusa concluiu com a credencial
    // de antes, e o sucesso dela vale para ela, não para a conta.
    public void CredencialAceita(AgentKind conta, long marca)
    {
        lock (gate)
            if (credenciaisRecusadas.TryGetValue(conta, out var recusa) && marca >= recusa.Geracao) credenciaisRecusadas.Remove(conta);
    }

    // Guarda da admissão, depois da reserva da escrita; devolve a marca da credencial desta admissão, tomada sob o gate. Login trocado
    // reabre; conferência vencida deixa esta admissão passar como teste antes do limite de recusas, ou, depois dele, só quando a
    // leitura da conta no host é aceita depois de uma leitura recusada; senão, ContaIndisponivelException até a próxima conferência.
    private async Task<long> ConferirCredencialRecusadaAsync(AgentKind conta, CancellationToken cancellationToken)
    {
        var (login, lida) = MarcaDoLoginNaGeracao(conta);
        var limite = opcoes[conta].RecusasDeCredencialAteOAviso;
        CredencialRecusada recusa;
        long geracao;
        lock (gate)
        {
            if (!credenciaisRecusadas.TryGetValue(conta, out recusa!)) return geracoesDaCredencial.GetValueOrDefault(conta);
            geracao = recusa.Geracao;
            if (LoginTrocado(recusa, login, lida))
            {
                credenciaisRecusadas.Remove(conta);
                return geracoesDaCredencial.GetValueOrDefault(conta);
            }
            var agora = relogio.GetUtcNow();
            if (agora < recusa.ProximaConferencia) throw EsperaDaCredencial(conta, recusa, limite);
            recusa.ProximaConferencia = agora + ConferenciaDaCredencialRecusada;
            if (recusa.Recusas <= limite) return Teste(recusa);
        }
        // Depois do limite, a conferência não abre sessão: lê a conta no host. As outras admissões já esperam a próxima conferência.
        var aceita = await LeituraDaContaAceitaAsync(conta, geracao, cancellationToken);
        lock (gate)
        {
            // Revalidado sob o gate: a conta reaberta durante a leitura (login novo, turno de teste concluído) admite; uma recusa que
            // chegou durante a leitura (outro objeto, ou a mesma credencial somando no mesmo) é posterior a ela, então esta leitura
            // não decide nada e a admissão espera a conferência da recusa nova.
            if (!credenciaisRecusadas.TryGetValue(conta, out var atual)) return geracoesDaCredencial.GetValueOrDefault(conta);
            if (!ReferenceEquals(atual, recusa) || atual.Geracao != geracao) throw EsperaDaCredencial(conta, atual, limite);
            if (aceita == true && recusa.LeituraRecusada) return Teste(recusa);
            throw EsperaDaCredencial(conta, recusa, limite);
        }

        // Sob o gate: esta admissão é o teste da credencial. Uma nova leitura aceita só conta depois de outra recusada.
        long Teste(CredencialRecusada emTeste)
        {
            emTeste.LeituraRecusadaNaGeracao = null;
            return emTeste.Geracao;
        }
    }

    // Uma espera da admissão com a credencial da conta recusada pelo provider (#511, AD-168) mantém o diagnóstico da recusa (conta,
    // sessão, instante e próxima conferência, com o prefixo da AD-141). Nulo sem espera, ou com o login trocado, que reabre a conta (e
    // então fala o motivo original).
    // * prazo nulo: a leitura de cota da admissão não passou, e ela é a reconferência da conta: com a conferência vencida, conta como
    //   feita e recusada (a próxima no mesmo intervalo); antes dela, o prazo da conferência em vigor.
    // * prazo informado: a espera da reserva da escrita (AD-141), que não confere a recusa: o prazo efetivo é o maior entre o dela e a
    //   conferência em vigor, e é o que o motivo mostra como próxima conferência; motivoDoHost diz por que a AD-141 espera.
    private ContaIndisponivelException? EsperaComODiagnosticoDaRecusa(AgentKind conta, DateTimeOffset? prazo, string? motivoDoHost)
    {
        var (login, lida) = MarcaDoLoginNaGeracao(conta);
        var limite = opcoes[conta].RecusasDeCredencialAteOAviso;
        lock (gate)
        {
            if (!credenciaisRecusadas.TryGetValue(conta, out var recusa)) return null;
            if (LoginTrocado(recusa, login, lida))
            {
                credenciaisRecusadas.Remove(conta);
                return null;
            }
            var agora = relogio.GetUtcNow();
            if (prazo is not { } daAd141)
            {
                if (agora >= recusa.ProximaConferencia) recusa.ProximaConferencia = agora + ConferenciaDaCredencialRecusada;
                return EsperaDaCredencial(conta, recusa, limite);
            }
            var efetivo = Limitada(daAd141 > recusa.ProximaConferencia ? daAd141 : recusa.ProximaConferencia);
            return new ContaIndisponivelException(
                MotivoDaCredencialRecusada(conta, recusa, limite, efetivo) +
                (string.IsNullOrWhiteSpace(motivoDoHost) ? "" : $"; credencial do host: {motivoDoHost}"), efetivo);
        }
    }

    // A marca do login do host lida fora do gate (a leitura do arquivo pode demorar), com a geração da credencial em que foi lida:
    // a de antes e a de depois da leitura são iguais, então nenhuma recusa foi registrada no meio dela. Se foi, a leitura pode ser
    // de um login que o host já trocou e é refeita; depois de poucas tentativas sem janela estável, a marca fica desconhecida (nula),
    // que nunca reabre a conta.
    private (string? Login, long Geracao) MarcaDoLoginNaGeracao(AgentKind conta)
    {
        if (credencial is null) return (null, MarcaDaCredencial(conta));
        for (var tentativa = 0; tentativa < 3; tentativa++)
        {
            var antes = MarcaDaCredencial(conta);
            var login = credencial.MarcaDoLogin(conta);
            if (MarcaDaCredencial(conta) == antes) return (login, antes);
        }
        return (null, MarcaDaCredencial(conta));
    }

    // Sob o gate: o login do host lido na geração `lida` é outro que o da recusa. Só vale quando nenhuma recusa foi registrada depois
    // da leitura: uma recusa nova (com o login que o host tem agora) faz da marca lida uma marca antiga, que não é renovação e não
    // apaga a espera nova nem o diagnóstico dela.
    private bool LoginTrocado(CredencialRecusada recusa, string? login, long lida) =>
        login is not null && login != recusa.Login && lida == geracoesDaCredencial.GetValueOrDefault(recusa.Conta);

    // O motivo da espera da AD-141 sem o prefixo, que o diagnóstico da recusa já traz.
    private static string MotivoDoHost(string motivo) =>
        motivo.StartsWith($"{AguardandoRenovacao}: ", StringComparison.Ordinal) ? motivo[(AguardandoRenovacao.Length + 2)..] : motivo;

    // Toda leitura da conta no host passa por aqui (#511, AD-168): a recusada fica anotada na espera em vigor, para a conferência
    // seguinte saber que uma leitura aceita é mudança, também quando quem leu foi a admissão por cota, o reset ou a renovação. Só
    // conta a leitura que começou com a geração da recusa em vigor: uma leitura iniciada antes de uma recusa nova (outra espera, ou a
    // mesma credencial somando) não diz nada sobre ela. Cada recusa invalida a anotação (a geração muda).
    private void AnotarLeitura(AgentKind conta, UsageQueryFailure? falha, long geracaoDoInicio)
    {
        if (falha != UsageQueryFailure.NotAuthenticated) return;
        lock (gate)
            if (credenciaisRecusadas.TryGetValue(conta, out var recusa) && recusa.Geracao == geracaoDoInicio)
                recusa.LeituraRecusadaNaGeracao = geracaoDoInicio;
    }

    // A leitura da cota usa o login da CLI no host, sem sessão nem custo de modelo: verdadeiro quando o provider respondeu, falso
    // quando recusou a autenticação, nulo quando a leitura não decide (falha comum, sem suporte, sem leitor).
    private async Task<bool?> LeituraDaContaAceitaAsync(AgentKind conta, long geracao, CancellationToken cancellationToken)
    {
        try
        {
            (cotas as LeitorDeCotaCompartilhado)?.Esquecer(conta);
            await cotas.ReadAsync(conta, cancellationToken);
            return true;
        }
        catch (UsageQueryException exception) when (exception.Failure == UsageQueryFailure.NotAuthenticated)
        {
            AnotarLeitura(conta, exception.Failure, geracao);
            return false;
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    private ContaIndisponivelException EsperaDaCredencial(AgentKind conta, CredencialRecusada recusa, int limite) =>
        new(MotivoDaCredencialRecusada(conta, recusa, limite), Limitada(recusa.ProximaConferencia));

    private static string MotivoDaCredencialRecusada(AgentKind conta, CredencialRecusada recusa, int limite,
        DateTimeOffset? proximaConferencia = null) =>
        $"{AguardandoRenovacao}: o provider recusou a credencial da conta {conta} na sessão {recusa.Sessao} em {recusa.Em:u}; " +
        $"próxima conferência em {proximaConferencia ?? recusa.ProximaConferencia:u}" +
        (recusa.Recusas > limite
            ? $" ({recusa.Recusas} recusas seguidas; a conta só volta com a credencial do host renovada ou aceita de novo na " +
              "conferência, sem abrir sessão até lá)"
            : recusa.Recusas > 1 ? $" ({recusa.Recusas} recusas seguidas)" : "");

    private static string AvisoDeRecusasSeguidas(AgentKind conta, CredencialRecusada recusa) =>
        $"O provider recusou a credencial da conta {conta} {recusa.Recusas} vezes seguidas (a última na sessão {recusa.Sessao} em " +
        $"{recusa.Em:u}). As execuções da conta continuam em espera, sem abrir sessão; a conta é conferida no host a cada " +
        $"{(int)ConferenciaDaCredencialRecusada.TotalMinutes} min e volta sozinha quando a credencial mudar ou voltar a ser aceita. " +
        $"Renove o login no host ({(conta == AgentKind.Claude ? "`claude auth login`" : "`codex login`")} com a conta do Worker). " +
        "Nada falhou e as worktrees continuam reservadas.";
}
