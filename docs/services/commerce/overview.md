# Commerce

Storefront sends customer requests through the customer gateway. Admin uses the
admin gateway. Each web app owns its [login and session](web.md). Neither web app
reads the service databases.

## Follow a request

1. Find the public operation and its service route in the [edge topology](../../../contracts/commerce/http/v1/edge-topology.json).
2. Follow the YARP route to the [Orders FastEndpoints handler](../../../src/services/commerce/orders/Orders.Host/Http/).
   The proxy forwards the response, including Problem Details.
3. Check the endpoint's [Keycloak resource and scope](../../identity/keycloak-authservices.md),
   then follow the request to its application handler. Use the
   [service layout](../../architecture/service-structure.md) to locate the
   corresponding persistence code or outbound client.

Orders owns the basket, checkout and payment state. [Licensing](../../../src/services/commerce/licensing/Licensing.Host/AGENTS.md) owns license state and exposes no browser business routes.
Their [private RPCs and durable events](../../../contracts/commerce/README.md)
connect the two services. The gateways expose HTTP operations only.

For service-level tests, exercise the service directly. Use the
[assembled test lane](../../testing/strategy.md) for a journey that crosses the
web app, gateway and services.
