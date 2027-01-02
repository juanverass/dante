namespace Dante.Worker.Sessions;

// Receives every event already stamped by AgentSession, in order per session. Delivery to the user (Telegram
// streaming, throttling, redaction) is #66; without a sink the registry still applies events to the session state.
public interface IAgentSessionEventSink
{
    Task PublishAsync(AgentSessionSnapshot session, AgentEvent agentEvent, CancellationToken cancellationToken);
}

// Observer of a reserved session that wants every refusal of the provider (429, usage limit) as soon as it is seen: when the
// driver receives it and before the registry cleans the session up or replaces the text by a generic error (#403, AD-133).
// Called from the driver's reading loop and from the registry: must not block nor throw.
public interface IAgentProviderErrorSink
{
    // A new refusal, reported by the driver once per refusal received from the provider (a 429 retried and another 429 later
    // are two calls).
    void ProviderRefusal(string message);

    // A failure seen by the registry, which may repeat a refusal the driver already reported.
    void ProviderError(string message);

    // The write session's credential could not be prepared at start (#513, AD-170): not a refusal of the provider. Only the
    // registry calls it, from the typed exception of the start, never from a text of the agent or the provider.
    void CredentialPreparationFailed(string reason) { }
}
