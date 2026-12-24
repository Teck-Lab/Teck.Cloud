# Commerce gateways

Follow the [gateway exception](../../../docs/service-structure.md#following-a-request-through-a-service)
and [edge contract](../../../docs/contracts/commerce/v1/edge-and-service-http.md).
Keep YARP routes, audience checks, token exchange and sanitized error projection
at the edge. Orders owns the business HTTP endpoints. Keep gRPC private and
expose only approved generated documents through the Admin catalogue.
Run the affected CustomerGateway or AdminGateway integration project.
