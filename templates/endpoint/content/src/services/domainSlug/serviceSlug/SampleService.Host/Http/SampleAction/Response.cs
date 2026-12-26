namespace Teck.Cloud.SampleDomain.SampleService.Host.Http.SampleAction;

/// <summary>Result of SampleAction.</summary>
/// <param name="Id">The affected item.</param>
public sealed record SampleActionResponse(Guid Id);
