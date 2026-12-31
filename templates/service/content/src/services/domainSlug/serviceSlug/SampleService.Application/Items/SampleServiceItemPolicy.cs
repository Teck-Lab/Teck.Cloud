namespace Teck.Cloud.SampleDomain.SampleService.Application.Items;

/// <summary>Application helper composed through generated service registrations.</summary>
/// <param name="clock">The application clock.</param>
public sealed class SampleServiceItemPolicy(TimeProvider clock)
{
    /// <summary>Gets the current UTC instant for item policy decisions.</summary>
    public DateTimeOffset Now => clock.GetUtcNow();
}
