import assert from "node:assert/strict";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import test from "node:test";
import { parse, stringify } from "yaml";

import { ADMIN_OPENAPI_FILE, verifyCommerceAdminWorkspace } from "./admin-workspace.mjs";

const contractRoot = path.resolve(import.meta.dirname, "..");
const ADMIN_FILE = ADMIN_OPENAPI_FILE;
const HTTP_METHOD_NAMES = ["get", "put", "post", "delete", "patch", "head", "options", "trace"];

function copyContract() {
  const parent = fs.mkdtempSync(path.join(os.tmpdir(), "teck-commerce-contract-"));
  const copied = path.join(parent, "commerce");
  fs.cpSync(contractRoot, copied, {
    recursive: true,
    filter: (source) => !/[\\/](bin|obj)([\\/]|$)/u.test(source),
  });
  return {
    root: copied,
    internalRoot: path.join(copied, "grpc", "v2"),
    parent,
    cleanup: () => fs.rmSync(parent, { recursive: true, force: true }),
  };
}

function expectCandidateRejected(mutate, label, expectedDiagnostic) {
  const contract = copyContract();
  try {
    mutate(contract.root);
    let failure;
    try {
      verifyCommerceAdminWorkspace({ root: contract.root });
    } catch (error) {
      failure = error;
    }
    assert.ok(failure, `${label} Admin workspace verifier rejects the mutation`);
    assert.ok(
      failure instanceof assert.AssertionError,
      `${label} reports a contract assertion, not ${failure?.constructor?.name}`,
    );
    assert.match(failure.message, expectedDiagnostic, `${label} reports its workspace diagnostic`);
  } finally {
    contract.cleanup();
  }
  assert.equal(
    fs.existsSync(contract.parent),
    false,
    `${label} removes the temporary contract tree`,
  );
}

function candidateOperationEntries(document) {
  return Object.entries(document.paths ?? {}).flatMap(([route, pathItem]) =>
    HTTP_METHOD_NAMES.filter((method) => pathItem?.[method]).map((method) => ({
      method: method.toUpperCase(),
      route,
      operation: pathItem[method],
    })),
  );
}

function mutateJson(directory, file, mutate) {
  const target = path.join(
    directory,
    file === "edge-topology.json" ? "http/v1" : "examples/v1",
    file,
  );
  const value = JSON.parse(fs.readFileSync(target, "utf8"));
  mutate(value);
  fs.writeFileSync(target, `${JSON.stringify(value, null, 2)}\n`);
}

function mutateOpenApi(directory, file, mutate) {
  const target = path.join(directory, "http/v1", file);
  const document = parse(fs.readFileSync(target, "utf8"));
  mutate(document);
  fs.writeFileSync(target, stringify(document));
}

function mutateOpenApiExample(directory, file, exampleName, mutate) {
  mutateOpenApi(directory, file, (document) => {
    const example = document.components.examples[exampleName];
    assert.ok(example, `example mutation anchor exists: ${file} ${exampleName}`);
    mutate(example.value);
  });
}

test("live Admin workspace contract validates and preserves the published HTTP boundary", () => {
  assert.deepEqual(verifyCommerceAdminWorkspace({ root: contractRoot }), {
    operations: 4,
    schemas: 11,
    examples: 12,
    fixtures: 8,
    errors: 5,
  });
  assert.equal(
    fs.existsSync(path.join(contractRoot, "http/v1/admin-workspace.candidate.openapi.yaml")),
    false,
    "stage-1 candidate OpenAPI is removed",
  );
  assert.deepEqual(
    fs
      .readdirSync(path.join(contractRoot, "examples/v1"))
      .filter((file) => file.startsWith("candidate-")),
    [],
    "stage-1 candidate fixtures are removed",
  );

  const admin = parse(
    fs.readFileSync(path.join(contractRoot, "http/v1/admin.openapi.yaml"), "utf8"),
  );
  const customer = parse(
    fs.readFileSync(path.join(contractRoot, "http/v1/customer.openapi.yaml"), "utf8"),
  );
  assert.equal(admin.info.version, "1.0.0", "live admin keeps the released version");

  const liveAdminOperations = candidateOperationEntries(admin);
  assert.deepEqual(
    liveAdminOperations
      .map(({ method, route, operation }) => [
        method,
        route,
        operation.operationId,
        operation["x-required-permission"],
      ])
      .sort(),
    [
      [
        "GET",
        "/v1/admin/commerce/tenants/{tenantId}/catalog",
        "getAdminCommerceCatalog",
        "CommerceOrdersRead",
      ],
      [
        "GET",
        "/v1/admin/commerce/tenants/{tenantId}/orders",
        "listAdminCommerceOrders",
        "CommerceOrdersRead",
      ],
      [
        "GET",
        "/v1/admin/commerce/tenants/{tenantId}/orders/{orderId}",
        "getAdminCommerceOrder",
        "CommerceOrdersRead",
      ],
      [
        "POST",
        "/v1/admin/commerce/tenants/{tenantId}/orders/{orderId}/decision",
        "decideAdminCommerceOrder",
        "CommerceOrdersDecide",
      ],
      [
        "POST",
        "/v1/admin/commerce/tenants/{tenantId}/orders/{orderId}/placement-evidence",
        "recordAdminPlacementEvidence",
        "CommercePlacementRecord",
      ],
      [
        "GET",
        "/v1/admin/commerce/organizations",
        "searchAdminCommerceOrganizations",
        "CommerceOrdersRead",
      ],
      [
        "GET",
        "/v1/admin/commerce/order-lookup/{orderId}",
        "resolveAdminCommerceOrder",
        "CommerceOrdersRead",
      ],
      [
        "GET",
        "/v1/admin/commerce/tenants/{tenantId}/workspace",
        "getAdminCommerceWorkspace",
        "CommerceOrdersRead",
      ],
      [
        "GET",
        "/v1/admin/commerce/order-work-queue",
        "listAdminCommerceOrderWorkQueue",
        "CommerceOrdersRead",
      ],
    ].sort(),
    "live admin exposes exactly the five existing and four workspace operations",
  );
  const liveAdminShapes = [
    [
      "/v1/admin/commerce/tenants/{tenantId}/catalog",
      "get",
      ["200", "400", "401", "403", "503"],
      "CatalogResponse",
    ],
    [
      "/v1/admin/commerce/tenants/{tenantId}/orders",
      "get",
      ["200", "400", "401", "403", "404", "503"],
      "AdminOrderPage",
    ],
    [
      "/v1/admin/commerce/tenants/{tenantId}/orders/{orderId}",
      "get",
      ["200", "400", "401", "403", "404", "503"],
      "AdminOrder",
    ],
    [
      "/v1/admin/commerce/tenants/{tenantId}/orders/{orderId}/decision",
      "post",
      ["200", "400", "401", "403", "404", "409", "503"],
      "AdminOrder",
    ],
    [
      "/v1/admin/commerce/tenants/{tenantId}/orders/{orderId}/placement-evidence",
      "post",
      ["200", "400", "401", "403", "404", "409", "503"],
      "AdminOrder",
    ],
    [
      "/v1/admin/commerce/organizations",
      "get",
      ["200", "400", "401", "403", "503"],
      "OrganizationPage",
    ],
    [
      "/v1/admin/commerce/order-lookup/{orderId}",
      "get",
      ["200", "400", "401", "403", "404", "503"],
      "Organization",
    ],
    [
      "/v1/admin/commerce/tenants/{tenantId}/workspace",
      "get",
      ["200", "400", "401", "403", "503"],
      "Workspace",
    ],
    [
      "/v1/admin/commerce/order-work-queue",
      "get",
      ["200", "400", "401", "403", "503"],
      "QueuePage",
    ],
  ];
  for (const [route, method, statuses, successSchema] of liveAdminShapes) {
    const operation = admin.paths[route][method];
    assert.deepEqual(
      Object.keys(operation.responses).sort(),
      statuses,
      `${method.toUpperCase()} ${route} status set stays frozen`,
    );
    assert.equal(
      operation.responses["200"].content["application/json"].schema.$ref,
      `#/components/schemas/${successSchema}`,
      `${method.toUpperCase()} ${route} success schema stays frozen`,
    );
  }
  assert.equal(
    admin.paths["/v1/admin/commerce/tenants/{tenantId}/orders/{orderId}/decision"].post.requestBody
      .content["application/json"].schema.$ref,
    "#/components/schemas/DecisionRequest",
    "live admin decision body stays frozen",
  );
  assert.equal(
    admin.paths["/v1/admin/commerce/tenants/{tenantId}/orders/{orderId}/placement-evidence"].post
      .requestBody.content["application/json"].schema.$ref,
    "#/components/schemas/PlacementEvidenceRequest",
    "live admin placement-evidence body stays frozen",
  );
  for (const route of [
    "/v1/admin/commerce/organizations",
    "/v1/admin/commerce/order-lookup/{orderId}",
    "/v1/admin/commerce/tenants/{tenantId}/workspace",
    "/v1/admin/commerce/order-work-queue",
  ]) {
    assert.equal(
      Object.hasOwn(admin.paths[route].get, "requestBody"),
      false,
      `live admin ${route} remains a read-only GET without a request body`,
    );
  }

  assert.deepEqual(
    candidateOperationEntries(customer)
      .map(({ method, route, operation }) => `${method} ${route} ${operation.operationId}`)
      .sort(),
    [
      "GET /v1/commerce/catalog getCommerceCatalog",
      "GET /v1/commerce/basket getCommerceBasket",
      "PUT /v1/commerce/basket putCommerceBasket",
      "GET /v1/commerce/orders listCommerceOrders",
      "POST /v1/commerce/orders createCommerceOrder",
      "GET /v1/commerce/orders/{orderId} getCommerceOrder",
    ].sort(),
    "live customer exposes exactly the six frozen operations",
  );

  const topology = JSON.parse(
    fs.readFileSync(path.join(contractRoot, "http/v1/edge-topology.json"), "utf8"),
  );
  assert.deepEqual(
    topology.routes
      .map(({ edge, method, path: route, operationId }) =>
        [edge, method, route, operationId].join(" "),
      )
      .sort(),
    [
      "customer GET /v1/commerce/catalog getCommerceCatalog",
      "customer GET /v1/commerce/basket getCommerceBasket",
      "customer PUT /v1/commerce/basket putCommerceBasket",
      "customer GET /v1/commerce/orders listCommerceOrders",
      "customer POST /v1/commerce/orders createCommerceOrder",
      "customer GET /v1/commerce/orders/{orderId} getCommerceOrder",
      "admin GET /v1/admin/commerce/tenants/{tenantId}/catalog getAdminCommerceCatalog",
      "admin GET /v1/admin/commerce/tenants/{tenantId}/orders listAdminCommerceOrders",
      "admin GET /v1/admin/commerce/tenants/{tenantId}/orders/{orderId} getAdminCommerceOrder",
      "admin POST /v1/admin/commerce/tenants/{tenantId}/orders/{orderId}/decision decideAdminCommerceOrder",
      "admin POST /v1/admin/commerce/tenants/{tenantId}/orders/{orderId}/placement-evidence recordAdminPlacementEvidence",
      "admin GET /v1/admin/commerce/organizations searchAdminCommerceOrganizations",
      "admin GET /v1/admin/commerce/order-lookup/{orderId} resolveAdminCommerceOrder",
      "admin GET /v1/admin/commerce/tenants/{tenantId}/workspace getAdminCommerceWorkspace",
      "admin GET /v1/admin/commerce/order-work-queue listAdminCommerceOrderWorkQueue",
    ].sort(),
    "live edge topology exposes exactly the fifteen frozen routes",
  );
});

test("Admin workspace verifier rejects invalid scope and path declarations", () => {
  expectCandidateRejected(
    (directory) =>
      mutateOpenApi(directory, ADMIN_FILE, ({ paths }) => {
        paths["/v1/commerce/leak"] = {
          get: {
            operationId: "leakLiveRoute",
            responses: { 200: { description: "Leak" } },
          },
        };
      }),
    "admin path outside approved scope",
    /admin path GET \/v1\/commerce\/leak is outside the approved nine-operation Admin v1 scope/u,
  );
  expectCandidateRejected(
    (directory) =>
      mutateOpenApi(directory, ADMIN_FILE, ({ paths }) => {
        paths["/v1/admin/commerce/tenants/{tenantId}/organizations"] = {
          get: {
            operationId: "searchTenantOrganizations",
            responses: { 200: { description: "Tenant scoped search" } },
          },
        };
      }),
    "admin path outside approved nine-operation scope",
    /outside the approved nine-operation Admin v1 scope/u,
  );
  expectCandidateRejected(
    (directory) =>
      mutateOpenApi(directory, ADMIN_FILE, ({ paths }) => {
        paths["/v1/admin/commerce/organizations"].get.parameters.push({
          $ref: "#/components/parameters/TenantId",
        });
      }),
    "candidate discovery tenant hint parameter",
    /searchAdminCommerceOrganizations[\s\S]*parameters must be exactly/u,
  );
  expectCandidateRejected(
    (directory) =>
      mutateOpenApi(directory, ADMIN_FILE, ({ paths }) => {
        paths["/v1/admin/commerce/organizations"].parameters = [
          {
            name: "tenantId",
            in: "query",
            required: false,
            schema: { type: "string" },
          },
        ];
      }),
    "candidate inherited Path Item tenant hint",
    /must not inherit Path Item parameters/u,
  );
  expectCandidateRejected(
    (directory) =>
      mutateOpenApi(directory, ADMIN_FILE, ({ paths }) => {
        const queue = paths["/v1/admin/commerce/order-work-queue"];
        queue.post = queue.get;
        delete queue.get;
      }),
    "candidate non-GET operation",
    /must be GET/u,
  );
  expectCandidateRejected(
    (directory) =>
      mutateOpenApi(directory, ADMIN_FILE, ({ paths }) => {
        paths["/v1/admin/commerce/organizations"].get["x-required-permission"] =
          "CommerceOrdersDecide";
      }),
    "candidate wrong permission",
    /must require CommerceOrdersRead/u,
  );
  expectCandidateRejected(
    (directory) =>
      mutateOpenApi(directory, ADMIN_FILE, ({ paths }) => {
        delete paths["/v1/admin/commerce/order-lookup/{orderId}"].get.responses["404"];
      }),
    "candidate missing lookup 404",
    /resolveAdminCommerceOrder[\s\S]*responses must be exactly/u,
  );
  expectCandidateRejected(
    (directory) =>
      mutateOpenApi(directory, ADMIN_FILE, ({ paths }) => {
        paths["/v1/admin/commerce/organizations"].get.responses["404"] = {
          $ref: "#/components/responses/NotFound",
        };
      }),
    "candidate extra search 404",
    /searchAdminCommerceOrganizations[\s\S]*responses must be exactly/u,
  );
});

test("Admin workspace verifier rejects invalid schema and example bounds", () => {
  expectCandidateRejected(
    (directory) =>
      mutateOpenApi(directory, ADMIN_FILE, ({ components }) => {
        components.parameters.OrganizationName.schema.maxLength = 101;
      }),
    "candidate name maxLength bound",
    /candidate name maxLength must be 100/u,
  );
  expectCandidateRejected(
    (directory) =>
      mutateOpenApi(directory, ADMIN_FILE, ({ components }) => {
        components.parameters.Limit.schema.maximum = 101;
      }),
    "candidate limit maximum bound",
    /candidate limit maximum must be 100/u,
  );
  expectCandidateRejected(
    (directory) =>
      mutateOpenApi(directory, ADMIN_FILE, ({ components }) => {
        components.parameters.MinAgeHours.schema.maximum = 8761;
      }),
    "candidate minAgeHours maximum bound",
    /candidate minAgeHours maximum must be 8760/u,
  );
  expectCandidateRejected(
    (directory) =>
      mutateOpenApi(directory, ADMIN_FILE, ({ components }) => {
        components.schemas.Workspace.properties.recentOrders.maxItems = 11;
      }),
    "candidate recentOrders maxItems bound",
    /candidate recentOrders maxItems must be 10/u,
  );
  expectCandidateRejected(
    (directory) =>
      mutateJson(directory, "example-admin-organization-search.json", ({ request }) => {
        request.name = "a";
      }),
    "candidate search name fixture bound",
    /candidate search fixture request name must be 2-100 characters/u,
  );
  expectCandidateRejected(
    (directory) =>
      mutateJson(directory, "example-admin-work-queue-first.json", ({ request }) => {
        request.limit = 101;
      }),
    "candidate queue limit fixture bound",
    /candidate queue first page request limit must be within inclusive bounds 1-100/u,
  );
  expectCandidateRejected(
    (directory) =>
      mutateJson(directory, "example-admin-work-queue-first.json", ({ page }) => {
        page.items[0].order.createdAt = "2026-11-25T19:00:00Z";
      }),
    "candidate queue age bound",
    /candidate queue first page\.items\[0\] age 1h is below minAgeHours 24/u,
  );
  for (const [label, mutateParameter, expectedDiagnostic] of [
    [
      "candidate Limit parameter name",
      (parameters) => {
        parameters.Limit.name = "pageSize";
      },
      /candidate Limit parameter name/u,
    ],
    [
      "candidate Limit parameter location",
      (parameters) => {
        parameters.Limit.in = "header";
      },
      /candidate Limit parameter location/u,
    ],
    [
      "candidate Limit parameter optionality",
      (parameters) => {
        parameters.Limit.required = true;
      },
      /candidate Limit parameter must be optional/u,
    ],
    [
      "candidate Limit parameter type",
      (parameters) => {
        parameters.Limit.schema.type = "string";
      },
      /candidate Limit parameter schema type must be integer/u,
    ],
    [
      "candidate Cursor parameter name",
      (parameters) => {
        parameters.Cursor.name = "after";
      },
      /candidate Cursor parameter name/u,
    ],
    [
      "candidate Cursor parameter location",
      (parameters) => {
        parameters.Cursor.in = "header";
      },
      /candidate Cursor parameter location/u,
    ],
    [
      "candidate Cursor parameter optionality",
      (parameters) => {
        parameters.Cursor.required = true;
      },
      /candidate Cursor parameter must be optional/u,
    ],
    [
      "candidate Cursor parameter type",
      (parameters) => {
        parameters.Cursor.schema.type = "integer";
      },
      /candidate Cursor parameter schema type must be string/u,
    ],
  ]) {
    expectCandidateRejected(
      (directory) =>
        mutateOpenApi(directory, ADMIN_FILE, ({ components }) => {
          mutateParameter(components.parameters);
        }),
      label,
      expectedDiagnostic,
    );
  }
  expectCandidateRejected(
    (directory) =>
      mutateOpenApi(directory, ADMIN_FILE, ({ components }) => {
        components.parameters.OrganizationName.schema.pattern = "\\S";
      }),
    "candidate OrganizationName trimmed pattern",
    /candidate OrganizationName schema pattern must enforce trimmed 2-100 characters/u,
  );
  expectCandidateRejected(
    (directory) =>
      mutateJson(directory, "example-admin-work-queue-first.json", ({ request }) => {
        request.minAgeHours = 25;
        request.maxAgeHours = 24;
      }),
    "candidate inverted queue age bounds",
    /candidate queue first page request minAgeHours must not exceed maxAgeHours/u,
  );
  expectCandidateRejected(
    (directory) =>
      mutateOpenApi(directory, ADMIN_FILE, ({ paths }) => {
        const operation = paths["/v1/admin/commerce/order-work-queue"].get;
        operation.description = operation.description.replace(
          "minAgeHours > maxAgeHours returns 400 invalid_request.",
          "Inverted ranges are rejected.",
        );
      }),
    "candidate queue description omits inverted age rule",
    /description must state minAgeHours > maxAgeHours returns 400 invalid_request/u,
  );
  expectCandidateRejected(
    (directory) =>
      mutateOpenApi(directory, ADMIN_FILE, ({ components }) => {
        delete components.schemas.OrderSummary.properties.createdAt.pattern;
      }),
    "candidate createdAt UTC Z pattern",
    /candidate OrderSummary\.createdAt must enforce RFC 3339 UTC timestamps ending in Z/u,
  );
  expectCandidateRejected(
    (directory) =>
      mutateJson(directory, "example-admin-work-queue-first.json", ({ page }) => {
        page.items[0].order.createdAt = "2026-11-23T20:15:00+01:00";
      }),
    "candidate queue offset createdAt rejected",
    /must be an RFC 3339 UTC timestamp ending in Z/u,
  );
  expectCandidateRejected(
    (directory) =>
      mutateOpenApi(directory, ADMIN_FILE, ({ paths }) => {
        const operation = paths["/v1/admin/commerce/order-work-queue"].get;
        operation.description = operation.description.replace(
          "trusted admin issuer, immutable staff subject, ",
          "",
        );
      }),
    "candidate queue cursor binding missing issuer and subject",
    /must document cursor binding to the trusted admin issuer/u,
  );
});

test("Admin workspace verifier rejects invalid status and failure examples", () => {
  expectCandidateRejected(
    (directory) =>
      mutateJson(directory, "example-admin-work-queue-outcomes.json", ({ page }) => {
        page.items[0].queueStatus = "paid_not_ready";
      }),
    "candidate pendingApproval misclassified",
    /candidate queue outcomes\.items\[0\] pendingApproval must map to awaiting_approval/u,
  );
  expectCandidateRejected(
    (directory) =>
      mutateJson(directory, "example-admin-work-queue-outcomes.json", ({ page }) => {
        page.items[3].order.fulfillmentStatus = "verifying";
      }),
    "candidate terminal failure misclassified",
    /candidate queue outcomes\.items\[3\] activation_failed must have terminal fulfillment status failed/u,
  );
  expectCandidateRejected(
    (directory) =>
      mutateJson(directory, "example-admin-work-queue-outcomes.json", ({ page }) => {
        page.items[0].order.status = "active";
      }),
    "candidate active order in queue",
    /not queue-eligible/u,
  );
  expectCandidateRejected(
    (directory) =>
      mutateJson(directory, "example-admin-workspace-empty.json", ({ response }) => {
        response.recentOrders.push({
          orderId: "c3d4e5f6-a7b8-4c9d-8e0f-2a3b4c5d6e7f",
          subscriptionId: null,
          status: "pendingApproval",
          createdAt: "2026-11-23T19:30:00Z",
          fulfillmentStatus: "awaitingEvidence",
        });
      }),
    "candidate empty workspace not empty",
    /candidate empty workspace must return Example South with an empty recent-order list/u,
  );
  expectCandidateRejected(
    (directory) => {
      mutateJson(directory, "example-admin-organization-search.json", ({ page }) => {
        page.items[1].displayName = "Example North";
      });
      mutateOpenApiExample(directory, ADMIN_FILE, "OrganizationSearchMixedCase", ({ items }) => {
        items[1].displayName = "Example North";
      });
    },
    "candidate mixed-case search missing distinct names",
    /candidate search example must identify both Example North and Example South/u,
  );
  expectCandidateRejected(
    (directory) =>
      mutateJson(directory, "example-admin-order-lookup-no-match.json", ({ response }) => {
        response.detail = "The order does not exist.\nException: internal details";
      }),
    "candidate unsanitized not_found detail",
    /candidate lookup no-match response detail must be single-line and sanitized/u,
  );
  expectCandidateRejected(
    (directory) =>
      mutateJson(directory, "example-admin-order-lookup-no-match.json", ({ response }) => {
        response.detail =
          "The order c3d4e5f6-a7b8-4c9d-8e0f-2a3b4c5d6e7f is not visible to this principal.";
      }),
    "candidate embedded identifier in Problem detail",
    /candidate lookup no-match response detail must not reveal identifiers/u,
  );
  expectCandidateRejected(
    (directory) =>
      mutateOpenApiExample(directory, ADMIN_FILE, "NotFoundProblem", (problem) => {
        problem.orderId = "c3d4e5f6-a7b8-4c9d-8e0f-2a3b4c5d6e7f";
      }),
    "candidate Problem example extension field",
    /Problem response 404 example notFound must not include unexpected Problem extension field "orderId"/u,
  );
  expectCandidateRejected(
    (directory) =>
      mutateOpenApiExample(directory, ADMIN_FILE, "NotFoundProblem", (problem) => {
        problem.type = "https://orders.internal.teck.cloud/problems/not-found";
      }),
    "candidate Problem example internal diagnostic type URL",
    /type must use the public Problem URI https:\/\/api\.teck\.cloud\/problems\/not-found/u,
  );
  expectCandidateRejected(
    (directory) =>
      mutateOpenApiExample(directory, ADMIN_FILE, "InvalidRequestProblem", (problem) => {
        problem.instance = "https://orders.internal.teck.cloud/v1/admin/commerce/organizations";
      }),
    "candidate Problem example internal diagnostic instance URL",
    /instance must be a public \/v1\/admin\/commerce path/u,
  );
  expectCandidateRejected(
    (directory) =>
      mutateJson(directory, "example-problems.json", ({ examples }) => {
        examples[3].tenantId = "a1b2c3d4-e5f6-4a7b-8c9d-0e1f2a3b4c5d";
      }),
    "problem catalog extension field",
    /problem catalog not_found must not include unexpected Problem extension field "tenantId"/u,
  );
  expectCandidateRejected(
    (directory) =>
      mutateOpenApi(directory, ADMIN_FILE, ({ components }) => {
        components.examples.InvalidRequestProblem.value.status = 403;
      }),
    "candidate mounted Problem status mismatch",
    /Problem response 400 example invalidRequest status must equal the mounted response status 400; found 403/u,
  );
  expectCandidateRejected(
    (directory) =>
      mutateOpenApi(directory, ADMIN_FILE, ({ components }) => {
        components.schemas.Problem.additionalProperties = false;
      }),
    "Problem schema drift",
    /admin Problem schema must retain additionalProperties true/u,
  );
});

test("Admin workspace verifier rejects invalid continuation and ordering examples", () => {
  expectCandidateRejected(
    (directory) =>
      mutateJson(directory, "example-admin-work-queue-next.json", ({ request }) => {
        request.cursor = "cursor_wrong";
      }),
    "candidate continuation cursor mismatch",
    /candidate queue continuation cursor must equal first-page nextCursor/u,
  );
  expectCandidateRejected(
    (directory) =>
      mutateJson(directory, "example-admin-work-queue-next.json", (fixture) => {
        fixture.pageClock = "2026-11-25T20:31:00Z";
      }),
    "candidate continuation clock change",
    /candidate queue continuation must keep the first-page clock/u,
  );
  expectCandidateRejected(
    (directory) =>
      mutateJson(directory, "example-admin-work-queue-outcomes.json", ({ page }) => {
        const [first, second] = page.items;
        page.items[0] = second;
        page.items[1] = first;
      }),
    "candidate queue unsorted page",
    /candidate queue outcomes items must sort createdAt DESC, orderId ASC/u,
  );
  expectCandidateRejected(
    (directory) => {
      const applySubMillisecondTimestamps = (items) => {
        const older = items.find(
          ({ order }) => order.orderId === "0a1b2c3d-4e5f-4a6b-8c7d-8e9f0a1b2c3d",
        );
        const newer = items.find(
          ({ order }) => order.orderId === "e5f6a7b8-c9d0-4e1f-8a2b-4c5d6e7f8091",
        );
        assert.ok(older && newer, "candidate queue fixture contains both sub-millisecond orders");
        older.order.createdAt = "2026-11-23T19:15:00.000000001Z";
        newer.order.createdAt = "2026-11-23T19:15:00.000000002Z";
      };
      mutateJson(directory, "example-admin-work-queue-outcomes.json", ({ page }) =>
        applySubMillisecondTimestamps(page.items),
      );
      mutateOpenApiExample(directory, ADMIN_FILE, "AdminWorkQueueOutcomes", ({ items }) =>
        applySubMillisecondTimestamps(items),
      );
    },
    "candidate queue sub-millisecond createdAt ordering",
    /candidate queue outcomes items must sort createdAt DESC, orderId ASC/u,
  );
  {
    const subMillisecondContract = copyContract();
    try {
      const olderOrderId = "0a1b2c3d-4e5f-4a6b-8c7d-8e9f0a1b2c3d";
      const newerOrderId = "e5f6a7b8-c9d0-4e1f-8a2b-4c5d6e7f8091";
      const olderCreatedAt = "2026-11-23T19:15:00.000000001Z";
      const newerCreatedAt = "2026-11-23T19:15:00.000000002Z";
      const newerOrder = {
        orderId: newerOrderId,
        subscriptionId: "f6a7b8c9-d0e1-4f2a-9b3c-5d6e7f8091a2",
        status: "pendingReadiness",
        createdAt: newerCreatedAt,
        fulfillmentStatus: "verifying",
      };
      const olderOrder = {
        orderId: olderOrderId,
        subscriptionId: null,
        status: "pendingReadiness",
        createdAt: olderCreatedAt,
        fulfillmentStatus: "ready",
      };
      const arrangeOutcomesByTimestamp = (items) => {
        const older = items.find(({ order }) => order.orderId === olderOrderId);
        const newer = items.find(({ order }) => order.orderId === newerOrderId);
        assert.ok(older && newer, "candidate queue fixture contains both sub-millisecond orders");
        older.order.createdAt = olderCreatedAt;
        newer.order.createdAt = newerCreatedAt;
        const olderIndex = items.indexOf(older);
        const newerIndex = items.indexOf(newer);
        if (newerIndex > olderIndex) {
          [items[olderIndex], items[newerIndex]] = [items[newerIndex], items[olderIndex]];
        }
      };
      mutateJson(
        subMillisecondContract.root,
        "example-admin-work-queue-outcomes.json",
        ({ page }) => arrangeOutcomesByTimestamp(page.items),
      );
      mutateOpenApiExample(
        subMillisecondContract.root,
        ADMIN_FILE,
        "AdminWorkQueueOutcomes",
        ({ items }) => arrangeOutcomesByTimestamp(items),
      );
      mutateJson(subMillisecondContract.root, "example-admin-work-queue-first.json", ({ page }) => {
        page.items[0].order = { ...newerOrder };
      });
      mutateOpenApiExample(
        subMillisecondContract.root,
        ADMIN_FILE,
        "AdminWorkQueueFirstPage",
        ({ items }) => {
          items[0].order = { ...newerOrder };
        },
      );
      mutateJson(subMillisecondContract.root, "example-admin-work-queue-next.json", ({ page }) => {
        page.items[0].order = { ...olderOrder };
      });
      mutateOpenApiExample(
        subMillisecondContract.root,
        ADMIN_FILE,
        "AdminWorkQueueNextPage",
        ({ items }) => {
          items[0].order = { ...olderOrder };
        },
      );
      assert.deepEqual(verifyCommerceAdminWorkspace({ root: subMillisecondContract.root }), {
        operations: 4,
        schemas: 11,
        examples: 12,
        fixtures: 8,
        errors: 5,
      });
    } finally {
      subMillisecondContract.cleanup();
    }
  }
  expectCandidateRejected(
    (directory) =>
      mutateJson(directory, "example-admin-order-lookup-no-match.json", ({ cases }) => {
        const unknown = cases.find(({ condition }) => condition === "unknown");
        unknown.orderId = "c3d4e5f6-a7b8-4c9d-8e0f-2a3b4c5d6e7f";
      }),
    "candidate unknown no-match uses known order",
    /candidate unknown no-match case orderId must not be a known fixture order/u,
  );
  expectCandidateRejected(
    (directory) =>
      mutateJson(directory, "example-admin-order-lookup-no-match.json", ({ cases }) => {
        const scoped = cases.find(({ condition }) => condition === "out_of_scope");
        scoped.orderId = "f7a8b9c0-d1e2-4f3a-8b4c-5d6e7f8091a2";
      }),
    "candidate out_of_scope no-match must use known lookup order",
    /candidate out_of_scope no-match case must use the known lookup order/u,
  );
  expectCandidateRejected(
    (directory) =>
      mutateJson(directory, "example-admin-order-lookup-no-match.json", ({ cases }) => {
        const scoped = cases.find(({ condition }) => condition === "out_of_scope");
        scoped.authorizedTenantIds.push("a1b2c3d4-e5f6-4a7b-8c9d-0e1f2a3b4c5d");
      }),
    "candidate out_of_scope no-match scope includes owner",
    /candidate out_of_scope no-match case scope must exclude the owning Example North tenant/u,
  );
  expectCandidateRejected(
    (directory) =>
      fs.rmSync(path.join(directory, "examples/v1/example-admin-workspace-empty.json")),
    "candidate missing fixture",
    /missing \["example-admin-workspace-empty\.json"\]/u,
  );
});
