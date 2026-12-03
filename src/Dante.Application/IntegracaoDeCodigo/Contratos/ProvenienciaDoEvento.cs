namespace Dante.Application.IntegracaoDeCodigo;

// De onde veio uma mudança de label, pelo que o provedor declara no próprio evento (#371, AD-91). No GitHub é o campo
// performed_via_github_app: objeto quando uma GitHub App agiu em nome da conta (o ator continua sendo a pessoa), null
// quando nenhuma GitHub App agiu. Direta NÃO prova ação manual: a interface web, a CLI gh, um OAuth App ou um token
// pessoal da mesma conta chegam todos iguais. Indeterminada (campo ausente) é o padrão e nunca autoriza.
public enum ProvenienciaDoEvento
{
    Indeterminada,
    Direta,
    ViaGitHubApp
}
