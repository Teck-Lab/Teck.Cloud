# Commerce gateways

Follow the [gateway exception](../../../docs/architecture/service-structure.md#following-a-request-through-a-service)
and [edge contract](../../../contracts/commerce/http/v1/edge-and-service-http.md).
Keep audience checks, token exchange and credential filtering at the edge.
Use a versioned YARP prefix per audience and service. Discover releases from the
service index. Keep operation lists, validation and permissions in the owning service.
Stream proxied responses through YARP, including Problem Details extensions,
Location and Retry-After. Generate errors only for gateway-owned failures.
Use a separate FastEndpoints slice for an approved BFF aggregation. Consume
service contracts and keep service implementations and persistence out of
both hosts and the shared gateway library. Keep gRPC private and
expose only generated operations and schemas matching each gateway. Keep staff documentation on loopback.
Run the affected CustomerGateway or AdminGateway integration project.
