using System.Globalization;
using Dante.Application.Execucoes;
using Microsoft.Extensions.Configuration;

namespace Dante.Infrastructure.Identidades;

// Um dono, várias interfaces (#402, AD-106). Lê Identidades:Donos:<nome> da configuração do host, uma lista de
// identidades de canal no formato canal:usuario (telegram:<id do usuário>, cli-local:<UID do SO>, web:<id>):
//
//   "Identidades": { "Donos": { "principal": [ "telegram:123456789", "cli-local:1000", "web:1" ] } }
//
// Só do host: nunca do banco, de prompt ou de mensagem. Ausente, nenhuma identidade é ligada e tudo continua como antes.
// Qualquer entrada inválida, ou a mesma identidade em dois donos, impede a partida com a causa; nada é ignorado em
// silêncio. Ligar não autoriza: o Telegram continua exigindo a allowlist, a supervisão o UID do socket e a web a sessão.
// Compartilhada pelo Worker e pela WebApi (#418), para que os dois processos leiam o vínculo pela mesma regra.
public static class LeituraDasIdentidades
{
    public const string Secao = "Identidades:Donos";
    public const string CanalTelegram = "telegram";
    public const string CanalCliLocal = "cli-local";
    public const string CanalWeb = "web";

    private static readonly string[] Canais = [CanalTelegram, CanalCliLocal, CanalWeb];

    public static IReadOnlyList<DonoConfigurado> Donos(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var donos = new List<DonoConfigurado>();
        foreach (var dono in configuration.GetSection(Secao).GetChildren())
        {
            // Lista (índices 0, 1, ...) ou um valor único: as duas formas que a configuração do host produz. As duas juntas
            // (por exemplo, um arquivo com a lista e uma variável de ambiente com o valor) são recusadas: escolher uma
            // esconderia a outra, inclusive uma identidade repetida em outro dono.
            var filhos = dono.GetChildren().ToArray();
            if (dono.Value is not null && filhos.Length > 0)
                throw new ArgumentException(
                    $"O dono {Secao}:{dono.Key} tem um valor único e uma lista ao mesmo tempo; use só uma das formas.");
            var valores = dono.Value is { } unico ? [unico] : filhos.Select(item => item.Value).ToArray();
            var identidades = valores.Select(valor => Identidade(dono.Key, valor)).ToArray();
            donos.Add(new DonoConfigurado(dono.Key, identidades));
        }
        return donos;
    }

    // O vínculo inteiro, conferido (identidade em dois donos e nome repetido também impedem a partida).
    public static IdentidadesDoDono Ler(IConfiguration configuration) => new(Donos(configuration));

    private static IdentidadeDeCanal Identidade(string dono, string? valor)
    {
        var partes = valor?.Split(':') ?? [];
        if (partes is not [var canal, var usuario] || !Canais.Contains(canal, StringComparer.Ordinal) ||
            !long.TryParse(usuario, NumberStyles.None, CultureInfo.InvariantCulture, out var id) ||
            (canal == CanalCliLocal ? id > uint.MaxValue : id == 0))
            throw new ArgumentException(
                $"Identidade inválida em {Secao}:{dono}: use {string.Join(", ", Canais)} seguido de ':' e o id numérico.");
        return new IdentidadeDeCanal(canal, id);
    }
}
