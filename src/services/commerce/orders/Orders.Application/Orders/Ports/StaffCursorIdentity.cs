namespace Teck.Cloud.Commerce.Orders.Application.Orders.Ports;

/// <summary>Authenticated principal bound to discovery continuations.</summary>
/// <param name="Issuer">The trusted staff realm.</param>
/// <param name="Subject">The immutable staff identifier.</param>
public sealed record StaffCursorIdentity(string Issuer, string Subject);
