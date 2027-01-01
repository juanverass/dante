namespace Dante.Infrastructure.Agentes.Sandbox;

// Tudo o que o bwrap recebe de uma sessão, já conferido no host (caminhos reais, sem link). Só caminhos: nenhum valor
// secreto passa por aqui, porque o argv do bwrap é visível dentro do sandbox.
internal sealed record PlanoDoSandbox(
    string Executavel,
    string NomeDoExecutavel,
    ModoDoSandbox Modo,
    string DiretorioDeTrabalho,
    IReadOnlyList<string> RaizesAdicionais,
    IReadOnlyList<string> DiretoriosGitComuns,
    string Estado,
    bool ComRede,
    string? CacheNuGet,
    string? DiretorioDoPostgreSql,
    bool ComFerramentas = false,
    IReadOnlyList<MontagemDoProjeto>? MontagensDoProjeto = null,
    string? AreaDeTrabalho = null,
    IReadOnlyList<string>? Entradas = null);

// Argumentos do bubblewrap (#341), na forma comprovada no spike #335:
// - todos os namespaces (usuário, PID, rede, IPC, UTS, cgroup), sem namespace de usuário aninhado; sem rede além de lo;
//   nova sessão; o tempo de vida é do scope, não do processo pai;
// - /usr do host só leitura; /etc sintético mínimo; /tmp, /run e /home privados; HOME próprio da sessão;
// - raízes de trabalho no mesmo caminho do host, graváveis só em Escrita; diretório Git comum sempre só leitura;
// - --remount-ro de /, /home e /run depois de todas as montagens: pontos de montagem criados pelo bwrap não viram área
//   gravável; graváveis ficam só as raízes (em Escrita), o HOME da sessão, /tmp e /dev/shm privados;
// - um init fixo (sem interpolação) sobe a ponte de rede quando há egress e faz exec do agente com "$@";
// - em LeituraIsolada (#401, AD-105), nenhuma raiz nem Git: só o diretório vazio próprio da sessão em /trabalho e, quando
//   há ferramentas concedidas, os sockets desta sessão só leitura em /run/dante-mcp com o repassador em /opt/dante/ponte;
// - em EscritaIsolada (#414, AD-107), nenhuma raiz nem Git: a área de trabalho da execução gravável em /trabalho e as
//   entradas declaradas só leitura em /entradas/<n>;
// - em Escrita, as ferramentas de build do projeto da sessão (#463, AD-146), só leitura sob /base; sem elas, nada muda.
internal static class MontagemDoBubblewrap
{
    // Arquivos de /etc do host necessários para TLS, .NET e resolução local; montados só se existirem.
    internal static readonly string[] EtcDoHost = ["/etc/ssl", "/etc/ca-certificates", "/etc/dotnet", "/etc/alternatives",
        "/etc/ld.so.cache", "/etc/localtime"];

    // Árvores do host que o bwrap monta (ou recria) em toda sessão, de qualquer modo: nada gravável do D.A.N.T.E. pode ficar
    // sob elas nem contê-las (#414, AD-107), ou outra sessão veria pelo caminho original.
    internal static readonly string[] SistemaDoHost = ["/usr", "/etc", "/bin", "/sbin", "/lib", "/lib64", "/proc", "/dev"];

    internal const string InitSemRede = "exec \"$@\"";

    // A ponte escuta em 127.0.0.1 do namespace isolado e repassa bytes ao socket do proxy do host. Sem ponte pronta em
    // 5 s o agente não começa (falha fechada).
    internal const string InitComRede =
        "/usr/bin/python3 -I -B " + AmbienteDoSandbox.DiretorioDaPonte + "/ponte.py " + AmbienteDoSandbox.DiretorioDoEgress +
        "/egress.sock 3128 </dev/null >/dev/null 2>&1 & " +
        "i=0; while ! (exec 3<>/dev/tcp/127.0.0.1/3128) 2>/dev/null; do i=$((i+1)); " +
        "if [ \"$i\" -ge 100 ]; then echo 'ponte de egress do sandbox indisponível' >&2; exit 125; fi; sleep 0.05; done; " +
        "exec \"$@\"";

    internal static IReadOnlyList<string> Argumentos(PlanoDoSandbox plano, IReadOnlyList<string> argumentosDoAgente)
    {
        var a = new List<string>
        {
            // --disable-userns: nenhum namespace de usuário aninhado (não depende do AppArmor do host).
            // Sem --die-with-parent: PR_SET_PDEATHSIG dispara quando morre a THREAD que fez o fork, e o .NET lança de uma
            // thread do pool, que é aposentada quando fica ociosa; o sandbox inteiro levaria SIGKILL no meio da sessão.
            // O fim do sandbox junto com o Worker é do scope da AD-63 (RuntimeMaxSec, stop e recuperação de órfãos).
            "--unshare-all", "--unshare-user", "--disable-userns", "--new-session",
            "--ro-bind", "/usr", "/usr",
            "--symlink", "usr/bin", "/bin", "--symlink", "usr/sbin", "/sbin",
            "--symlink", "usr/lib", "/lib", "--symlink", "usr/lib64", "/lib64",
            "--proc", "/proc", "--dev", "/dev",
            "--tmpfs", "/tmp", "--tmpfs", "/run", "--tmpfs", "/home", "--dir", "/etc"
        };
        foreach (var caminho in EtcDoHost) a.AddRange(["--ro-bind-try", caminho, caminho]);
        foreach (var arquivo in new[] { "passwd", "group", "hosts", "nsswitch.conf" })
            a.AddRange(["--ro-bind", Path.Combine(plano.Estado, "etc", arquivo), "/etc/" + arquivo]);
        a.AddRange(["--bind", Path.Combine(plano.Estado, "home"), AmbienteDoSandbox.Home]);
        a.AddRange(["--ro-bind", plano.Executavel, AmbienteDoSandbox.DiretorioDoAgente + "/" + plano.NomeDoExecutavel]);
        if (plano.Modo == ModoDoSandbox.LeituraIsolada)
        {
            if (plano.DiretorioDeTrabalho != AmbienteDoSandbox.DiretorioIsolado || plano.RaizesAdicionais.Count > 0 ||
                plano.DiretoriosGitComuns.Count > 0)
                throw new AgentProcessStartException("Leitura isolada não monta repositório; sessão recusada.");
            a.AddRange(["--bind", Path.Combine(plano.Estado, "trabalho"), AmbienteDoSandbox.DiretorioIsolado]);
        }
        else if (plano.Modo == ModoDoSandbox.EscritaIsolada)
        {
            if (plano.DiretorioDeTrabalho != AmbienteDoSandbox.DiretorioIsolado || plano.RaizesAdicionais.Count > 0 ||
                plano.DiretoriosGitComuns.Count > 0 || plano.AreaDeTrabalho is null || plano.ComFerramentas)
                throw new AgentProcessStartException("Escrita isolada só monta a área de trabalho da execução; sessão recusada.");
            a.AddRange(["--bind", plano.AreaDeTrabalho, AmbienteDoSandbox.DiretorioIsolado]);
            var entradas = plano.Entradas ?? [];
            for (var i = 0; i < entradas.Count; i++)
                a.AddRange(["--ro-bind", entradas[i], AmbienteDoSandbox.DiretorioDasEntradas + "/" + (i + 1)]);
        }
        else
        {
            var vinculo = plano.Modo == ModoDoSandbox.Escrita ? "--bind" : "--ro-bind";
            foreach (var raiz in new[] { plano.DiretorioDeTrabalho }.Concat(plano.RaizesAdicionais))
                a.AddRange([vinculo, raiz, raiz]);
            // Depois das raízes: o arquivo .git de cada worktree (aponta o diretório Git) e o diretório Git comum ficam só
            // leitura mesmo dentro de uma raiz gravável; um ponto de montagem também não pode ser apagado nem renomeado.
            foreach (var raiz in new[] { plano.DiretorioDeTrabalho }.Concat(plano.RaizesAdicionais))
                a.AddRange(["--ro-bind-try", raiz + "/.git", raiz + "/.git"]);
            foreach (var git in plano.DiretoriosGitComuns) a.AddRange(["--ro-bind", git, git]);
        }
        if (plano.CacheNuGet is not null) a.AddRange(["--ro-bind", plano.CacheNuGet, AmbienteDoSandbox.Home + "/.nuget/packages"]);
        foreach (var montagem in plano.MontagensDoProjeto ?? [])
        {
            if (plano.Modo != ModoDoSandbox.Escrita || !CaminhosDoSandbox.DestinoSobABase(montagem.Destino))
                throw new AgentProcessStartException("Ferramentas de projeto só na escrita e sob /base; sessão recusada.");
            a.AddRange(["--ro-bind", montagem.Origem, montagem.Destino]);
        }
        if (plano.DiretorioDoPostgreSql is not null)
            a.AddRange(["--ro-bind", plano.DiretorioDoPostgreSql, AmbienteDoSandbox.DiretorioDoPostgreSql]);
        if (plano.ComRede || plano.ComFerramentas)
            a.AddRange(["--ro-bind", Path.Combine(plano.Estado, "ponte"), AmbienteDoSandbox.DiretorioDaPonte]);
        if (plano.ComRede) a.AddRange(["--ro-bind", Path.Combine(plano.Estado, "egress"), AmbienteDoSandbox.DiretorioDoEgress]);
        if (plano.ComFerramentas)
            a.AddRange(["--ro-bind", Path.Combine(plano.Estado, "mcp"), AmbienteDoSandbox.DiretorioDasFerramentas]);
        // /home e /run são tmpfs próprios do sandbox: sem remontá-los, o agente gravaria ali (sem chegar ao host), e a
        // única área gravável fora das raízes tem de ser o HOME, o /tmp e o /dev/shm privados da sessão.
        a.AddRange(["--remount-ro", "/home", "--remount-ro", "/run", "--remount-ro", "/",
            "--chdir", plano.DiretorioDeTrabalho, "--hostname", "sandbox",
            "--", "/usr/bin/bash", "-c", plano.ComRede ? InitComRede : InitSemRede, "dante-sandbox",
            AmbienteDoSandbox.DiretorioDoAgente + "/" + plano.NomeDoExecutavel]);
        a.AddRange(argumentosDoAgente);
        return a;
    }
}
