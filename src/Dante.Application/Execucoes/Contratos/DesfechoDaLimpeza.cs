namespace Dante.Application.Execucoes;

// Removida, ou preservada com o motivo (alterações, commits além da base, estado ilegível).
public sealed record DesfechoDaLimpeza(bool Removida, string? MotivoDaPreservacao);

// O recuo da branch de uma worktree preservada do commit que a entrega gravou e não publicou para o commit publicado na PR (#240, AD-165):
// Preservado é a ref que guarda o commit entregue; Recusa, por que nada foi movido.
public sealed record DesfechoDoRecuo(string? Preservado, string? Recusa);
