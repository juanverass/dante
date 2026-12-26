namespace Dante.Application.Artefatos;

// Conteúdo dos artefatos num diretório privado do host (#425, AD-109), endereçado pelo SHA-256: o mesmo conteúdo é um
// arquivo só, de qualquer execução. Quem confere o hash é o caso de uso; o adaptador só grava, lê e apaga bytes, nunca
// segue link e nunca apaga nada por conta própria (nem na partida do Worker).
public interface IConteudoDeArtefatos
{
    // Grava se ainda não existe; se existe com outro conteúdo (alterado no disco), substitui pelo informado, que é o do
    // hash. Se já existe certo, renova a data de gravação: o arquivo reaproveitado conta como recente para a carência da
    // limpeza. Durável ao retornar.
    Task GravarAsync(string sha256, ReadOnlyMemory<byte> conteudo, CancellationToken cancellationToken = default);

    // Os bytes guardados para o hash, sem conferir, até um byte além de tamanhoMaximo; nulo quando não há arquivo. Link,
    // entrada especial (FIFO, socket) ou hard link no lugar do arquivo é recusado com InvalidOperationException, sem bloquear.
    Task<byte[]?> LerAsync(string sha256, long tamanhoMaximo, CancellationToken cancellationToken = default);

    // Hashes guardados há mais tempo que o instante informado (o arquivo de uma entrega em curso ainda é recente).
    Task<IReadOnlyList<string>> ListarAnterioresAAsync(DateTimeOffset instante, CancellationToken cancellationToken = default);

    // Falso quando não havia arquivo.
    Task<bool> ApagarAsync(string sha256, CancellationToken cancellationToken = default);

    // Exclusão mútua por hash, entre todas as instâncias do processo (o Worker é instância única no host): a entrega a
    // mantém da gravação do arquivo até o commit da linha, e a limpeza, da conferência das referências até a remoção. Assim
    // a limpeza nunca acha "sem referência" um conteúdo cuja linha está sendo gravada, nem apaga o arquivo que uma entrega
    // acabou de reaproveitar. Liberada ao descartar.
    Task<IAsyncDisposable> ReservarAsync(string sha256, CancellationToken cancellationToken = default);
}
