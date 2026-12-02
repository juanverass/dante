using System.Globalization;
using Dante.Application.IntegracaoDeCodigo;

namespace Dante.Cli.Saida;

// Saída legível do plano no terminal (#361): o mesmo conteúdo essencial do JSON, em português e sanitizado. Não é
// contrato para scripts (use --json); a ordem das seções, porém, é fixa: situação, repositório e política, Issue, base
// e hash, grupo e agentes, gates a–h com motivo, bloqueios, etapas e riscos.
public static class PlanoDaEsteiraTexto
{
    public static void Escrever(PlanoDaEsteiraDto plano, TextWriter saida)
    {
        ArgumentNullException.ThrowIfNull(plano);
        Escrever(PlanoDaEsteiraJson.Mapear(plano), saida);
    }

    // A partir do contrato v1 (#362): o mesmo texto para o plano montado aqui e para o recebido do host remoto.
    public static void Escrever(PlanoDaEsteiraJson.PlanoJson dados, TextWriter saida)
    {
        ArgumentNullException.ThrowIfNull(dados);
        ArgumentNullException.ThrowIfNull(saida);

        saida.WriteLine("D.A.N.T.E. - plano Sombra da esteira (somente leitura: nada foi executado, gravado ou enviado)");
        saida.WriteLine($"Situação:            {Situacao(dados.Situacao)}");
        saida.WriteLine($"Obtido em:           {Data(dados.ObtidoEm)}");
        saida.WriteLine();

        saida.WriteLine($"Repositório:         {dados.Pedido.Repositorio}" + (dados.Repositorio is { } repo
            ? $" -> {repo.NomeCompleto} (ID {repo.Id}, conexão {repo.Conexao})"
            : " (não lido no GitHub)"));
        saida.WriteLine($"Política:            " + (dados.Politica is { } politica
            ? $"v{politica.Versao} ({Curto(politica.Hash)})"
            : "não lida"));
        saida.WriteLine($"Seleção:             {dados.Selecao.Situacao}" +
            (dados.Selecao.MotivoDaFalha is { } motivo ? $" ({motivo})" : "") +
            $"; candidatas: {Lista(dados.Selecao.Candidatas.Select(n => $"#{n}"))}" +
            $"; excluídas: {Lista(dados.Selecao.Excluidas.Select(e => $"#{e.Numero} {e.Motivo}"))}");

        if (dados.Issue is { } issue)
        {
            saida.WriteLine($"Issue:               #{issue.Numero} (ID {issue.Id}) {issue.Titulo}");
            saida.WriteLine($"                     {issue.Url}");
            saida.WriteLine($"Base:                {issue.BranchBase} @ {issue.ShaBase}");
            saida.WriteLine($"Autorizada por:      {Lista(issue.AutorizadaPor.Select(u => $"{u.Login} ({u.Id})"))}");
        }
        else
        {
            saida.WriteLine($"Issue:               nenhuma" +
                (dados.Pedido.Issue is { } pedida ? $" (#{pedida} pedida não é candidata)" : " candidata"));
            if (dados.Repositorio is { } lido)
                saida.WriteLine($"Base:                {lido.BranchPadrao} @ {lido.ShaBase}");
        }
        saida.WriteLine($"Hash da identidade:  {dados.HashDaIdentidade}");
        saida.WriteLine();

        saida.WriteLine($"Grupo:               " + (dados.Grupo is { } grupo
            ? $"{grupo.Nome} v{grupo.Versao} ({Curto(grupo.Hash)})"
            : $"{dados.Pedido.Grupo ?? "-"} (não resolvido)"));
        saida.WriteLine($"Implementador:       {dados.Implementador ?? "-"}");
        saida.WriteLine($"Revisor:             {dados.Revisor ?? "-"}");
        foreach (var agente in dados.Agentes)
        {
            var cota = agente.Cota is { } lida
                ? $"cota {lida.Situacao}" + (lida.MaiorPercentual is { } percentual
                    ? $" ({percentual.ToString("0.#", CultureInfo.InvariantCulture)}%)" : "")
                : "cota não lida";
            saida.WriteLine($"  - {agente.Papel}: {agente.Handle} ({agente.Driver} v{agente.Versao}), " +
                (agente.Escreve ? $"escreve ({agente.Confinamento ?? "sem confinamento"})" : "somente leitura") +
                $", {cota}" + (agente.Recusa is { } recusa ? $"; recusa: {recusa}" : ""));
        }
        saida.WriteLine();

        saida.WriteLine("Gates:");
        foreach (var gate in dados.Gates)
        {
            saida.WriteLine($"  [{gate.Letra}] {gate.Nome}: {gate.Situacao}");
            saida.WriteLine($"      {gate.Motivo}");
        }
        saida.WriteLine($"Bloqueios:           {(dados.Bloqueadores.Count == 0 ? "nenhum" : string.Join(", ", dados.Bloqueadores))}");
        saida.WriteLine();

        saida.WriteLine("Etapas previstas (nenhuma é executada pelo plano):");
        foreach (var etapa in dados.Etapas)
            saida.WriteLine($"  {etapa.Ordem,2}. {etapa.Tipo}" +
                (etapa.Agente is { } agente ? $" ({etapa.Papel}: {agente})" : "") +
                (etapa.Gates.Count > 0 ? $" [gates {string.Join(",", etapa.Gates)}]" : ""));
        if (dados.Riscos.Count > 0)
        {
            saida.WriteLine();
            saida.WriteLine("Riscos:");
            foreach (var risco in dados.Riscos) saida.WriteLine($"  - {risco}");
        }
    }

    // Só a situação exata de espera é mostrada como tal; qualquer outro valor (inclusive desconhecido) é bloqueio.
    private static string Situacao(string situacao) => situacao switch
    {
        nameof(SituacaoDoPlanoDaEsteira.AguardandoAutorizacaoHumana) => "AGUARDANDO AUTORIZAÇÃO HUMANA (nada executável)",
        _ => "BLOQUEADO"
    };

    private static string Data(DateTimeOffset data) => data.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    private static string Curto(string? hash) => hash is { Length: > 12 } ? hash[..12] : hash ?? "-";

    private static string Lista(IEnumerable<string> itens)
    {
        var texto = string.Join(", ", itens);
        return texto.Length == 0 ? "nenhuma" : texto;
    }
}
