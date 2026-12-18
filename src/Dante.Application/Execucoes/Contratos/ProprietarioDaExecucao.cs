namespace Dante.Application.Execucoes;

// Quem consulta ou controla uma execução (#305): o canal que recebeu o pedido e a pessoa nele, a mesma autoridade de
// origem gravada na execução (AD-66). Neutro de interface: o Telegram informa o seu canal e o id do usuário autorizado;
// uma interface futura informa o próprio canal e identidade autenticada. Execução de outro proprietário é tratada
// exatamente como inexistente.
//
// Um dono, várias interfaces (#402, AD-106): o adaptador resolve a identidade de canal pela configuração do host
// (IdentidadesDoDono) e entrega o dono canônico, com todas as identidades de canal ligadas a ele. Canal e IdDoUsuario
// continuam sendo a interface por onde o pedido veio: é o que um registro novo grava como origem e o que o autor dos
// eventos registra. EDono aceita qualquer identidade ligada; sem vínculo, só a própria.
public sealed record ProprietarioDaExecucao
{
    public ProprietarioDaExecucao(string canal, long idDoUsuario) : this(canal, idDoUsuario, null, null)
    {
    }

    public ProprietarioDaExecucao(string canal, long idDoUsuario, string? identidadeCanonica,
        IEnumerable<IdentidadeDeCanal>? ligadas)
    {
        var propria = new IdentidadeDeCanal(canal, idDoUsuario);
        Canal = canal;
        IdDoUsuario = idDoUsuario;
        IdentidadeCanonica = string.IsNullOrWhiteSpace(identidadeCanonica) ? null : identidadeCanonica;
        Identidades = [.. new[] { propria }.Concat(ligadas ?? []).Distinct()];
    }

    public string Canal { get; }
    public long IdDoUsuario { get; }

    // Nome do dono na configuração do host; nulo quando a identidade de canal não está ligada a nenhum.
    public string? IdentidadeCanonica { get; }

    // A identidade de canal da interface (sempre a primeira) e as outras ligadas ao mesmo dono.
    public IReadOnlyList<IdentidadeDeCanal> Identidades { get; }

    public bool EDono(string canal, long idDoUsuario) =>
        Identidades.Any(identidade => identidade.E(canal, idDoUsuario));

    // Registrado como autor nos eventos do ledger: a interface por onde a decisão veio.
    public string Autor => $"{Canal}:{IdDoUsuario.ToString(System.Globalization.CultureInfo.InvariantCulture)}";

    public bool Equals(ProprietarioDaExecucao? other) =>
        other is not null && Canal == other.Canal && IdDoUsuario == other.IdDoUsuario &&
        IdentidadeCanonica == other.IdentidadeCanonica && Identidades.SequenceEqual(other.Identidades);

    public override int GetHashCode() => HashCode.Combine(Canal, IdDoUsuario, IdentidadeCanonica, Identidades.Count);
}

// Uma identidade num canal de interface (telegram, cli-local, web): o mesmo par gravado como dono dos registros.
public sealed record IdentidadeDeCanal
{
    public IdentidadeDeCanal(string canal, long idDoUsuario)
    {
        if (string.IsNullOrWhiteSpace(canal) || canal.Length > Dante.Domain.Execucoes.Execucao.TamanhoMaximoDoCanal)
            throw new ArgumentException("Canal do proprietário inválido.", nameof(canal));
        Canal = canal;
        IdDoUsuario = idDoUsuario;
    }

    public string Canal { get; }
    public long IdDoUsuario { get; }

    public bool E(string canal, long idDoUsuario) =>
        string.Equals(Canal, canal, StringComparison.Ordinal) && IdDoUsuario == idDoUsuario;

    public override string ToString() =>
        $"{Canal}:{IdDoUsuario.ToString(System.Globalization.CultureInfo.InvariantCulture)}";
}
