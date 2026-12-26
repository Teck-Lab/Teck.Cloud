namespace SharedKernel.Infrastructure.IntegrationTests;

/// <summary>Consumes the JSON-routed contract through the durable inbox and records one committed effect.</summary>
public static class JsonDurableProbeHandler
{
    /// <summary>Fails the first attempt, then records the durable delivery in the EF transaction.</summary>
    /// <param name="message">The JSON-routed contract.</param>
    /// <param name="context">The write context.</param>
    /// <param name="attempts">Controlled failure counter shared with the binary probe.</param>
    /// <exception cref="TimeoutException">The first attempt simulates a transient consumer failure.</exception>
    public static void Handle(JsonDurableProbe message, MessageDbContext context, DeliveryAttempts attempts)
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(attempts);
        if (attempts.Increment(message.RecordId) == 1)
        {
            throw new TimeoutException("Controlled transient JSON consumer failure.");
        }

        _ = context.Add(new Delivery { Id = message.RecordId });
    }
}
