import assert from "node:assert/strict";
import { spawnSync } from "node:child_process";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import test from "node:test";
import { fileURLToPath } from "node:url";
import { parse, stringify } from "yaml";

const repoRoot = path.resolve(path.dirname(fileURLToPath(import.meta.url)), "..");
const commerceRoot = path.join(repoRoot, "docs/contracts/commerce");
const contractRoot = path.join(commerceRoot, "v1");
const verifier = path.join(repoRoot, "tools/verify-commerce-contract.mjs");
const SHARED_ACTIVE_ID = "0f0e0d0c-0b0a-4999-8877-665544332211";
const DEDICATED_APPROVED_ID = "2b3c4d5e-6f70-4a1b-9c2d-3e4f50617283";
const GRANT_PENDING_ID = "9c0d1e2f-3a4b-4c5d-8e9f-001122334455";
const CUSTOMER_PAGE = ["example-orders-page.json", "customer.openapi.yaml", "OrdersPage"];
const ADMIN_PAGE = ["example-admin-orders-page.json", "admin.openapi.yaml", "AdminOrdersPage"];

function copyContract() {
  const parent = fs.mkdtempSync(path.join(os.tmpdir(), "teck-commerce-contract-"));
  const copied = path.join(parent, "commerce");
  fs.cpSync(commerceRoot, copied, {
    recursive: true,
    filter: (source) => !/[\\/](bin|obj)([\\/]|$)/u.test(source),
  });
  return {
    root: path.join(copied, "v1"),
    internalRoot: path.join(copied, "internal", "v2"),
    parent,
    cleanup: () => fs.rmSync(parent, { recursive: true, force: true }),
  };
}

function runVerifier(root, internalRoot = path.resolve(root, "../internal/v2")) {
  return spawnSync(process.execPath, [verifier], {
    encoding: "utf8",
    env: {
      ...process.env,
      TECK_COMMERCE_CONTRACT_ROOT: root,
      TECK_COMMERCE_INTERNAL_V2_ROOT: internalRoot,
    },
    timeout: 120_000,
  });
}

function expectRejected(mutate, label, expectedDiagnostic) {
  const contract = copyContract();
  try {
    mutate(contract.root);
    const result = runVerifier(contract.root, contract.internalRoot);
    assert.equal(result.error, undefined, `${label} verifier process starts`);
    assert.equal(result.signal, null, `${label} verifier process is not signalled`);
    assert.equal(result.status, 1, `${label} exits with a contract assertion failure`);
    assert.match(result.stderr, expectedDiagnostic, `${label} reports its semantic diagnostic`);
    assert.doesNotMatch(
      result.stderr,
      /ERR_MODULE_NOT_FOUND|matches OpenAPI example|fixture parity/u,
    );
  } finally {
    contract.cleanup();
  }
  assert.equal(
    fs.existsSync(contract.parent),
    false,
    `${label} removes the whole temporary contract tree, including internal/v2`,
  );
}

function mutateJson(directory, file, mutate) {
  const target = path.join(directory, file);
  const value = JSON.parse(fs.readFileSync(target, "utf8"));
  mutate(value);
  fs.writeFileSync(target, `${JSON.stringify(value, null, 2)}\n`);
}

function mutateTopology(directory, mutate) {
  mutateJson(directory, "edge-topology.json", mutate);
}

function mutateText(directory, file, from, to) {
  const target = path.join(directory, file);
  const text = fs.readFileSync(target, "utf8");
  assert.ok(text.includes(from), `mutation anchor exists in ${file}: ${from}`);
  fs.writeFileSync(target, text.replace(from, to));
}

function mutateOpenApi(directory, file, mutate) {
  const target = path.join(directory, file);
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

function mutatePage(directory, [file, openApi, component], mutate) {
  mutateJson(directory, file, ({ page }) => mutate(page.items));
  mutateOpenApiExample(directory, openApi, component, ({ items }) => mutate(items));
}

function pageOrder(items, orderId) {
  const order = items.find((item) => item.orderId === orderId);
  assert.ok(order, `page fixture contains ${orderId}`);
  return order;
}

function mutatePaidReplay(directory, mutate) {
  mutateJson(directory, "example-checkout-replay-paid.json", ({ response }) => mutate(response));
  mutateOpenApiExample(directory, "customer.openapi.yaml", "PaidCheckoutReplay", mutate);
}

function readFixture(directory, file) {
  return JSON.parse(fs.readFileSync(path.join(directory, file), "utf8"));
}

function setPendingReadinessReplay(directory) {
  mutatePaidReplay(directory, (response) => {
    Object.assign(response.order, {
      status: "pendingReadiness",
      revision: 3,
      updatedAt: "2026-11-23T20:14:00Z",
      license: null,
    });
    response.checkoutUrl = null;
  });
}

function setGrantPendingReplay(directory) {
  setPendingReadinessReplay(directory);
  mutateJson(directory, "example-checkout-replay-paid.json", (fixture) => {
    fixture.expectReadyPlacement = true;
  });
}

function insertSharedAdminSnapshot(directory, mutate) {
  const { order } = readFixture(directory, "example-admin-order-shared-ready.json");
  mutate(order);
  mutatePage(directory, ADMIN_PAGE, (items) => {
    assert.ok(!items.some((item) => item.orderId === order.orderId));
    const index = items.findIndex((item) => item.orderId === DEDICATED_APPROVED_ID);
    assert.ok(index >= 0);
    items.splice(index, 0, order);
  });
}

test("checker rejects an invalid Admin-only OpenAPI response example", () => {
  expectRejected(
    (directory) =>
      mutateOpenApiExample(directory, "admin.openapi.yaml", "AdminOrderVerifying", (order) => {
        order.stripeInvoiceId = "in_test_private";
      }),
    "Admin OpenAPI privacy",
    /admin mutation response AdminOrderVerifying\.stripeInvoiceId is forbidden/u,
  );
});

test("checker rejects an invalid dedicated checkout OpenAPI example total", () => {
  expectRejected(
    (directory) =>
      mutateOpenApiExample(
        directory,
        "customer.openapi.yaml",
        "CreatedDedicatedCheckout",
        (response) => {
          response.order.total.amountMinor = 3501;
        },
      ),
    "OpenAPI-only dedicated checkout total",
    /customer OpenAPI example CreatedDedicatedCheckout\.order order total/u,
  );
});

test("checker rejects a pending readiness Admin snapshot with a pending payment", () => {
  expectRejected(
    (directory) => {
      mutateJson(directory, "example-admin-order-grant-pending.json", (fixture) => {
        fixture.order.payment.status = "pending";
        fixture.order.payment.paidThrough = null;
      });
      mutateOpenApiExample(directory, "admin.openapi.yaml", "AdminOrderGrantPending", (order) => {
        order.payment.status = "pending";
        order.payment.paidThrough = null;
      });
    },
    "pending readiness paid gate",
    /example-admin-order-grant-pending\.json pending readiness gate paid/u,
  );
});

test("checker rejects a final rejection hidden by pending payment", () => {
  expectRejected(
    (directory) => {
      mutateJson(directory, "example-admin-order-rejected.json", (fixture) => {
        fixture.order.status = "pendingPayment";
        fixture.order.payment.status = "pending";
        fixture.order.payment.paidThrough = null;
      });
      mutateOpenApiExample(directory, "admin.openapi.yaml", "AdminOrderRejected", (order) => {
        order.status = "pendingPayment";
        order.payment.status = "pending";
        order.payment.paidThrough = null;
      });
    },
    "rejected status precedence",
    /example-admin-order-rejected\.json rejection is final/u,
  );
});

test("checker rejects immutable order facts changed across projection instants", () => {
  expectRejected(
    (directory) => {
      mutateJson(directory, "example-order-shared-active.json", (fixture) => {
        fixture.order.createdAt = "2026-11-23T18:59:00Z";
      });
      mutateOpenApiExample(directory, "customer.openapi.yaml", "SharedActiveOrder", (order) => {
        order.createdAt = "2026-11-23T18:59:00Z";
      });
    },
    "immutable order creation instant",
    /immutable createdAt binding/u,
  );
});

test("checker rejects desiredRevision in either public order schema", () => {
  for (const [filename, schemaName] of [
    ["customer.openapi.yaml", "CustomerOrder"],
    ["admin.openapi.yaml", "AdminOrder"],
  ])
    expectRejected(
      (directory) => {
        const target = path.join(directory, filename);
        const document = parse(fs.readFileSync(target, "utf8"));
        document.components.schemas[schemaName].properties.desiredRevision = {
          type: "integer",
          minimum: 1,
        };
        fs.writeFileSync(target, stringify(document));
      },
      `${schemaName} internal generation schema privacy`,
      new RegExp(`${schemaName} hides desiredRevision`, "u"),
    );
});

test("checker accepts grant-pending replay with exact same-intent Admin evidence", () => {
  const contract = copyContract();
  try {
    setGrantPendingReplay(contract.root);
    const { response: replay } = readFixture(contract.root, "example-checkout-replay-paid.json");
    const { response: created } = readFixture(
      contract.root,
      "example-checkout-created-shared.json",
    );
    assert.equal(replay.order.orderId, created.order.orderId);
    assert.equal(replay.order.subscriptionId, created.order.subscriptionId);
    assert.equal(replay.order.license, null);
    assert.equal(replay.checkoutUrl, null);
    insertSharedAdminSnapshot(contract.root, (order) => {
      order.status = replay.order.status;
      order.revision = replay.order.revision;
      order.updatedAt = replay.order.updatedAt;
      order.fulfillment.observedAt = replay.order.updatedAt;
    });
    const result = runVerifier(contract.root, contract.internalRoot);
    assert.equal(result.status, 0, `${result.stdout}${result.stderr}`);
  } finally {
    contract.cleanup();
  }
});

test("checker rejects grant-pending replay without exact same-intent Admin evidence", () => {
  expectRejected(
    setGrantPendingReplay,
    "grant-pending replay Admin evidence",
    /example-checkout-replay-paid\.json\.order requires same-snapshot Admin ready grant-pending evidence/u,
  );
});

for (const fulfillment of [
  { status: "awaitingEvidence", placementId: null, evidenceReference: null, failureCode: null },
  { status: "verifying", failureCode: "probe_unavailable" },
]) {
  test(`checker accepts a same-intent replay with ${fulfillment.status} placement`, () => {
    const contract = copyContract();
    try {
      setPendingReadinessReplay(contract.root);
      const { response: replay } = readFixture(contract.root, "example-checkout-replay-paid.json");
      insertSharedAdminSnapshot(contract.root, (order) => {
        order.status = replay.order.status;
        order.revision = replay.order.revision;
        order.updatedAt = replay.order.updatedAt;
        Object.assign(order.fulfillment, fulfillment, { observedAt: null });
      });
      const result = runVerifier(contract.root, contract.internalRoot);
      assert.equal(result.status, 0, `${result.stdout}${result.stderr}`);
    } finally {
      contract.cleanup();
    }
  });
}
test("checker rejects grant-pending replay without a matching first-create intent", () => {
  expectRejected(
    (directory) => {
      const grantPending = JSON.parse(
        fs.readFileSync(path.join(directory, "example-order-grant-pending.json"), "utf8"),
      ).order;
      mutateJson(directory, "example-checkout-replay-paid.json", (fixture) => {
        fixture.response.order = grantPending;
        fixture.response.checkoutUrl = null;
      });
      mutateOpenApiExample(directory, "customer.openapi.yaml", "PaidCheckoutReplay", (response) => {
        response.order = grantPending;
        response.checkoutUrl = null;
      });
    },
    "grant-pending replay first-create binding",
    /shared replay order binding/u,
  );
});

for (const [label, file, exampleName, mutateCustomer] of [
  ["detail", "example-order-shared-active.json", "SharedActiveOrder", (value) => value.order],
  [
    "page",
    "example-orders-page.json",
    "OrdersPage",
    (value) => pageOrder(value.page.items, SHARED_ACTIVE_ID),
  ],
  [
    "replay",
    "example-checkout-replay-paid.json",
    "PaidCheckoutReplay",
    (value) => value.response.order,
  ],
])
  test(`checker rejects an unclamped active ${label} license expiry`, () => {
    expectRejected(
      (directory) => {
        mutateJson(directory, file, (fixture) => {
          mutateCustomer(fixture).license.expiresAt = "2026-12-23T20:00:00Z";
        });
        mutateOpenApiExample(directory, "customer.openapi.yaml", exampleName, (value) => {
          const order =
            exampleName === "OrdersPage"
              ? pageOrder(value.items, SHARED_ACTIVE_ID)
              : (value.order ?? value);
          order.license.expiresAt = "2026-12-23T20:00:00Z";
        });
      },
      `active ${label} license expiry clamp`,
      /order license expiry clamp/u,
    );
  });

test("checker rejects an active Admin order with stale ready evidence", () => {
  expectRejected(
    (directory) => {
      mutateJson(directory, "example-admin-order-ready.json", (fixture) => {
        fixture.order.fulfillment.observedAt = "2026-11-23T19:30:00Z";
      });
      mutateOpenApiExample(directory, "admin.openapi.yaml", "AdminOrderReady", (order) => {
        order.fulfillment.observedAt = "2026-11-23T19:30:00Z";
      });
    },
    "active Admin stale ready proof",
    /ready proof is fresh/u,
  );
});

test("checker rejects a shared page total mismatch", () => {
  expectRejected(
    (directory) =>
      mutatePage(directory, CUSTOMER_PAGE, (items) => {
        pageOrder(items, SHARED_ACTIVE_ID).total.amountMinor = 1001;
      }),
    "customer page item total",
    /example-orders-page\.json\.items\[\d+\] order total/u,
  );
});

test("checker rejects an active page item without a license", () => {
  expectRejected(
    (directory) =>
      mutatePage(directory, CUSTOMER_PAGE, (items) => {
        pageOrder(items, SHARED_ACTIVE_ID).license = null;
      }),
    "active page customer license",
    /example-orders-page\.json\.items\[\d+\] active license/u,
  );
});

for (const [gate, mutate] of [
  ["paid", (order) => Object.assign(order.payment, { status: "pending", paidThrough: null })],
  [
    "approved",
    (order) =>
      Object.assign(order.approval, {
        status: "pending",
        actorId: null,
        reason: null,
        occurredAt: null,
      }),
  ],
  ["ready", (order) => Object.assign(order.fulfillment, { status: "verifying", observedAt: null })],
]) {
  test(`checker rejects an active Admin order without the ${gate} gate`, () => {
    expectRejected(
      (directory) => {
        mutateJson(directory, "example-admin-order-ready.json", ({ order }) => mutate(order));
        mutateOpenApiExample(directory, "admin.openapi.yaml", "AdminOrderReady", mutate);
      },
      `active Admin ${gate} gate`,
      new RegExp(`example-admin-order-ready\\.json active gate ${gate}`, "u"),
    );
  });
}

test("checker rejects an Admin page total mismatch", () => {
  expectRejected(
    (directory) =>
      mutatePage(directory, ADMIN_PAGE, (items) => {
        pageOrder(items, DEDICATED_APPROVED_ID).total.amountMinor = 3501;
      }),
    "Admin page item total",
    /example-admin-orders-page\.json\.items\[\d+\] order total/u,
  );
});

test("checker rejects grant-pending evidence exactly at its freshness limit", () => {
  expectRejected(
    (directory) => {
      const expireProof = (order) => {
        order.fulfillment.observedAt = "2026-11-23T20:01:00Z";
      };
      mutateJson(directory, "example-admin-order-grant-pending.json", ({ order }) =>
        expireProof(order),
      );
      mutateOpenApiExample(directory, "admin.openapi.yaml", "AdminOrderGrantPending", expireProof);
    },
    "grant-pending Admin freshness boundary",
    /example-admin-order-grant-pending\.json ready proof is fresh/u,
  );
});

test("checker rejects terminal probe_unavailable on an Admin page item", () => {
  expectRejected(
    (directory) =>
      mutatePage(directory, ADMIN_PAGE, (items) => {
        const order = pageOrder(items, DEDICATED_APPROVED_ID);
        order.status = "failed";
        order.fulfillment = {
          status: "failed",
          placementId: "5d6e7f80-91a2-4c3d-9e4f-506172839405",
          evidenceReference: "evidence://ops/2026-11-23/dedicated-primary-check",
          observedAt: order.updatedAt,
          failureCode: "probe_unavailable",
        };
      }),
    "terminal page probe failure",
    /terminal fulfillment failure code/u,
  );
});

test("checker rejects a retryable probe failure marked terminal", () => {
  expectRejected(
    (directory) => {
      mutateJson(directory, "example-admin-order-failed.json", (fixture) => {
        fixture.order.fulfillment.failureCode = "probe_unavailable";
      });
      mutateOpenApiExample(directory, "admin.openapi.yaml", "AdminOrderFailed", (order) => {
        order.fulfillment.failureCode = "probe_unavailable";
      });
    },
    "terminal probe failure",
    /terminal fulfillment failure code/u,
  );
});

test("checker rejects a desired event tenant mismatch", () => {
  expectRejected(
    (directory) =>
      mutateJson(directory, "example-license-desired.json", (fixture) => {
        fixture.event.tenantId = "8f0e0d0c-0b0a-4999-8877-665544332211";
      }),
    "desired outcome tenant binding",
    /desired outcome tenant binding|license claims tenant binding/u,
  );
});

test("checker rejects desired/outcome generation mismatch", () => {
  expectRejected(
    (directory) =>
      mutateJson(directory, "example-license-desired.json", (fixture) => {
        fixture.event.revision = 8;
      }),
    "desired outcome generation",
    /desired outcome generation/u,
  );
});

test("checker rejects desired/outcome expiry mismatch", () => {
  expectRejected(
    (directory) =>
      mutateJson(directory, "example-license-desired.json", (fixture) => {
        fixture.event.notAfter = "2026-11-23T20:31:00Z";
      }),
    "desired outcome expiry",
    /desired outcome expiry/u,
  );
});

test("checker rejects verification claims with the wrong key", () => {
  expectRejected(
    (directory) =>
      mutateJson(directory, "example-license-verification.json", (fixture) => {
        fixture.valid.claims.keyId = "K2";
      }),
    "license claims key binding",
    /license claims key binding/u,
  );
});

test("checker rejects verification claims for a different tenant", () => {
  expectRejected(
    (directory) =>
      mutateJson(directory, "example-license-verification.json", (fixture) => {
        fixture.valid.claims.tenantId = "8f0e0d0c-0b0a-4999-8877-665544332211";
      }),
    "license claims tenant binding",
    /license claims tenant binding/u,
  );
});

test("checker rejects shared verification claims that drift from the active snapshot", () => {
  expectRejected(
    (directory) =>
      mutateJson(directory, "example-license-verification-shared.json", (fixture) => {
        fixture.valid.claims.orderId = DEDICATED_APPROVED_ID;
      }),
    "shared license claims order binding",
    /shared license claims order binding/u,
  );
});

test("checker rejects shared verification claims for a different verified tenant", () => {
  expectRejected(
    (directory) =>
      mutateJson(directory, "example-license-verification-shared.json", (fixture) => {
        fixture.valid.claims.tenantId = "8f0e0d0c-0b0a-4999-8877-665544332211";
      }),
    "shared license claims verified tenant context",
    /shared license claims verified tenant context/u,
  );
});

test("checker rejects paid replay with a different order binding", () => {
  expectRejected(
    (directory) => {
      mutateJson(directory, "example-checkout-replay-paid.json", (fixture) => {
        fixture.response.order.orderId = "8f0e0d0c-0b0a-4999-8877-665544332211";
      });
      mutateOpenApiExample(directory, "customer.openapi.yaml", "PaidCheckoutReplay", (response) => {
        response.order.orderId = "8f0e0d0c-0b0a-4999-8877-665544332211";
      });
    },
    "paid replay order binding",
    /shared replay order binding/u,
  );
});

test("checker rejects a non-ready paid replay without exact Admin payment evidence", () => {
  expectRejected(
    setPendingReadinessReplay,
    "pending readiness paid replay without matching Admin snapshot",
    /example-checkout-replay-paid\.json\.order requires same-snapshot Admin paid replay evidence/u,
  );
});

test("checker rejects a paid replay copied from the unpaid first-create response", () => {
  expectRejected(
    (directory) => {
      const { response: created } = readFixture(directory, "example-checkout-created-shared.json");
      mutatePaidReplay(directory, (replay) => {
        Object.assign(replay, structuredClone(created));
      });
    },
    "paid replay copied from unpaid create",
    /shared PaidCheckoutReplay must be paid/u,
  );
});

test("checker rejects an active replay without exact same-intent Admin evidence", () => {
  expectRejected(
    (directory) =>
      mutatePaidReplay(directory, ({ order }) => {
        order.revision = 5;
        order.updatedAt = "2026-11-23T20:17:00Z";
      }),
    "active replay Admin evidence",
    /example-checkout-replay-paid\.json\.order requires same-snapshot Admin active grant/u,
  );
});

test("checker rejects conflicting Admin fulfillment at the active replay instant", () => {
  expectRejected(
    (directory) =>
      insertSharedAdminSnapshot(directory, (order) => {
        order.fulfillment.evidenceReference = "evidence://ops/2026-11-23/shared-other-check";
      }),
    "conflicting exact-instant Admin fulfillment",
    /same-snapshot fulfillment agreement \(evidenceReference\)/u,
  );
});

for (const file of [
  "example-basket-cleared.json",
  "example-checkout-replay-paid.json",
  "example-order-grant-pending.json",
  "example-order-probe-retrying.json",
  "example-admin-order-grant-pending.json",
  "example-admin-order-probe-retrying.json",
  "example-admin-order-shared-ready.json",
]) {
  test(`checker rejects missing ${file}`, () => {
    expectRejected(
      (directory) => fs.rmSync(path.join(directory, file)),
      `missing ${file}`,
      new RegExp(`missing required fixture ${RegExp.escape(file)}`, "u"),
    );
  });
}

for (const destination of ["removed", "409 JSON", "201 problem+json"]) {
  test(`checker rejects a paid replay mount ${destination}`, () => {
    expectRejected(
      (directory) =>
        mutateOpenApi(directory, "customer.openapi.yaml", ({ paths }) => {
          const responses = paths["/v1/commerce/orders"].post.responses;
          const content = responses["201"].content;
          const json = content["application/json"];
          const { paidReplay } = json.examples;
          delete json.examples.paidReplay;
          const media = { schema: json.schema, examples: { paidReplay } };
          if (destination === "409 JSON") {
            responses["409"] = {
              description: "Misplaced replay",
              content: { "application/json": media },
            };
          } else if (destination === "201 problem+json") {
            content["application/problem+json"] = media;
          }
        }),
      `checkout paid replay mount ${destination}`,
      /createCommerceOrder 201 application\/json paidReplay must reference PaidCheckoutReplay/u,
    );
  });
}

test("checker rejects a vacuous empty 201 schema with intact example refs", () => {
  expectRejected(
    (directory) =>
      mutateOpenApi(directory, "customer.openapi.yaml", ({ paths }) => {
        paths["/v1/commerce/orders"].post.responses["201"].content["application/json"].schema = {};
      }),
    "vacuous customer checkout response schema",
    /createCommerceOrder 201 application\/json response schema must reference CreateOrderResponse/u,
  );
});

test("checker rejects a checkout response mounted under another 201 schema", () => {
  expectRejected(
    (directory) =>
      mutateOpenApi(directory, "customer.openapi.yaml", ({ paths }) => {
        paths["/v1/commerce/orders"].post.responses["201"].content["application/json"].schema = {
          $ref: "#/components/schemas/Basket",
        };
      }),
    "checkout examples under another response schema",
    /createCommerceOrder 201 application\/json response schema must reference CreateOrderResponse/u,
  );
});

const ADMIN_ORDER_PATH = "/v1/admin/commerce/tenants/{tenantId}/orders/{orderId}";
function adminMutationExamples(paths, route) {
  return paths[`${ADMIN_ORDER_PATH}/${route}`].post.responses["200"].content["application/json"]
    .examples;
}

test("checker rejects evidence response mounted on the decision instead", () => {
  expectRejected(
    (directory) =>
      mutateOpenApi(directory, "admin.openapi.yaml", ({ paths }) => {
        const evidence = adminMutationExamples(paths, "placement-evidence");
        adminMutationExamples(paths, "decision").verifying = evidence.verifying;
        delete evidence.verifying;
      }),
    "misplaced Admin verifying mount",
    /recordAdminPlacementEvidence 200 application\/json verifying must reference AdminOrderVerifying/u,
  );
});

test("checker requires decision approved mount even with the detail approved mount", () => {
  expectRejected(
    (directory) =>
      mutateOpenApi(directory, "admin.openapi.yaml", ({ paths }) => {
        delete adminMutationExamples(paths, "decision").approved;
      }),
    "missing Admin approved decision mount",
    /decideAdminCommerceOrder 200 application\/json approved must reference AdminOrderApproved/u,
  );
});

test("checker rejects an intact Admin decision mount without a response schema", () => {
  expectRejected(
    (directory) =>
      mutateOpenApi(directory, "admin.openapi.yaml", ({ paths }) => {
        delete paths[`${ADMIN_ORDER_PATH}/decision`].post.responses["200"].content[
          "application/json"
        ].schema;
      }),
    "Admin decision response schema absent",
    /decideAdminCommerceOrder 200 application\/json response schema is missing or invalid/u,
  );
});

for (const [request, route, operationId] of [
  ["DecideOrderRequest", "decision", "decideAdminCommerceOrder"],
  ["RecordPlacementEvidenceRequest", "placement-evidence", "recordAdminPlacementEvidence"],
]) {
  test(`checker rejects ${request} without the route order_id`, () => {
    expectRejected(
      (directory) => {
        const body = readProtoMessage(directory, request);
        assert.ok(body.includes("  string order_id = 4;\n"));
        mutateText(directory, "orders.proto", body, body.replace("  string order_id = 4;\n", ""));
      },
      `${request} missing route target`,
      new RegExp(`${request} preserves action fields and appends order_id at tag 4`, "u"),
    );
  });

  test(`checker rejects ${operationId} without its order UUID parameter`, () => {
    expectRejected(
      (directory) =>
        mutateOpenApi(directory, "admin.openapi.yaml", ({ paths }) => {
          const operation = paths[`${ADMIN_ORDER_PATH}/${route}`].post;
          operation.parameters = operation.parameters.filter(
            (p) => p.$ref !== "#/components/parameters/OrderId",
          );
        }),
      `${operationId} missing route order parameter`,
      new RegExp(`${operationId} requires the orderId UUID path parameter`, "u"),
    );
  });
}

function readProtoMessage(directory, request) {
  const source = fs.readFileSync(path.join(directory, "orders.proto"), "utf8");
  const body = source.match(new RegExp(`message ${request} \\{[^}]*\\}`, "u"))?.[0];
  assert.ok(body, `${request} exists`);
  return body;
}

for (const page of [CUSTOMER_PAGE, ADMIN_PAGE]) {
  for (const key of ["updatedAt", "orderId tie-breaker"]) {
    test(`checker rejects ${page[2]} with inverted ${key} order`, () => {
      expectRejected(
        (directory) =>
          mutatePage(directory, page, (items) => {
            const [latest, next] = items;
            assert.equal(next.orderId, GRANT_PENDING_ID);
            if (key === "orderId tie-breaker") {
              assert.ok(latest.orderId < next.orderId);
              next.updatedAt = latest.updatedAt;
              // Keep the Admin ready proof fresh at the retimed page snapshot.
              if (page === ADMIN_PAGE) next.fulfillment.observedAt = next.updatedAt;
              assert.equal(latest.updatedAt, next.updatedAt);
            } else {
              assert.ok(Date.parse(latest.updatedAt) > Date.parse(next.updatedAt));
            }
            [items[0], items[1]] = [next, latest];
          }),
        `${page[2]} inverted ${key} order`,
        new RegExp(
          `${RegExp.escape(page[0])}\\.items\\[1\\] page order updatedAt desc, orderId asc`,
          "u",
        ),
      );
    });
  }
}

test("checker rejects protobuf desired_revision presence being removed", () => {
  expectRejected(
    (directory) =>
      mutateText(
        directory,
        "orders.proto",
        "  optional uint32 desired_revision = 11;",
        "  uint32 desired_revision = 11;",
      ),
    "desired revision optional presence",
    /Expected values to be strictly deep-equal/u,
  );
});

test("checker rejects a customer example that leaks the internal generation", () => {
  expectRejected(
    (directory) => {
      mutateJson(directory, "example-order-shared-active.json", (fixture) => {
        fixture.order.desiredRevision = 7;
      });
      mutateOpenApiExample(directory, "customer.openapi.yaml", "SharedActiveOrder", (order) => {
        order.desiredRevision = 7;
      });
    },
    "customer desired revision privacy",
    /desiredRevision is forbidden in this projection/u,
  );
});

test("valid commerce contract passes schema, example, lifecycle and protobuf checks", () => {
  const result = runVerifier(contractRoot);
  assert.equal(result.status, 0, `${result.stdout}${result.stderr}`);
  assert.match(result.stdout, /Validated \d+ operations/u);
});

test("checker rejects an invalid tenant UUID in a durable event", () => {
  expectRejected(
    (directory) =>
      mutateJson(directory, "example-license-desired.json", (fixture) => {
        fixture.event.tenantId = "not-a-uuid";
      }),
    "invalid tenant UUID",
    /tenantId must be a lowercase UUID/u,
  );
});

test("checker rejects an unknown customer order status", () => {
  expectRejected(
    (directory) =>
      mutateJson(directory, "example-order-payment-pending.json", (fixture) => {
        fixture.order.status = "futureState";
      }),
    "unknown order status",
    /status must be one of/u,
  );
});

test("checker rejects staff-only fields exposed in a customer example", () => {
  expectRejected(
    (directory) =>
      mutateJson(directory, "example-order-shared-active.json", (fixture) => {
        fixture.order.payment = { status: "paid", paidThrough: null };
      }),
    "staff-only customer field",
    /\.payment is forbidden/u,
  );
});

test("checker rejects a wrong required field type in an example", () => {
  expectRejected(
    (directory) =>
      mutateJson(directory, "example-order-payment-pending.json", (fixture) => {
        fixture.order.total.amountMinor = "1000";
      }),
    "invalid money type",
    /amountMinor must be integer/u,
  );
});

test("checker rejects a missing required fixture", () => {
  expectRejected(
    (directory) => fs.rmSync(path.join(directory, "example-problems.json")),
    "missing required fixture",
    /ENOENT.*example-problems\.json/su,
  );
});

test("checker rejects an unknown license rejection code", () => {
  expectRejected(
    (directory) =>
      mutateJson(directory, "example-license-verification.json", (fixture) => {
        fixture.rejections.find((rejection) => rejection.rejection === "expired").rejection =
          "unknown_reason";
      }),
    "unknown license rejection",
    /rejections\[1\]\.rejection has unsupported code unknown_reason/u,
  );
});

test("checker rejects protobuf field numbering out of schema order", () => {
  expectRejected(
    (directory) =>
      mutateText(
        directory,
        "orders.proto",
        "  uint32 desired_revision = 4;",
        "  uint32 desired_revision = 5;",
      ),
    "protobuf field numbering",
    /CheckCurrentEntitlementRequest\.desired_revision must use field number 4/u,
  );
});

test("checker rejects a missing internal entitlement RPC", () => {
  expectRejected(
    (directory) =>
      mutateText(
        directory,
        "orders.proto",
        "  rpc CheckCurrentEntitlement(CheckCurrentEntitlementRequest)\n      returns (CheckCurrentEntitlementResponse);\n",
        "",
      ),
    "missing CheckCurrentEntitlement RPC",
    /CheckCurrentEntitlement/u,
  );
});

test("checker rejects an edge route to an unknown cluster", () => {
  expectRejected(
    (directory) =>
      mutateTopology(directory, (topology) => {
        topology.routes[0].clusterId = "orders-v9";
      }),
    "edge route with an unknown cluster",
    /unknown cluster|orders-v9/iu,
  );
});

test("checker rejects a duplicated public operation mapping", () => {
  expectRejected(
    (directory) =>
      mutateTopology(directory, (topology) => {
        topology.routes.push({ ...topology.routes[0], path: "/v1/commerce/dup" });
      }),
    "duplicated public operation mapping",
    /duplicate/iu,
  );
});

test("checker rejects a missing public operation mapping", () => {
  expectRejected(
    (directory) =>
      mutateTopology(directory, (topology) => {
        topology.routes = topology.routes.filter(
          ({ operationId }) => operationId !== "getCommerceCatalog",
        );
      }),
    "missing public operation mapping",
    /missing|getCommerceCatalog/iu,
  );
});

test("checker rejects a non-Orders public route", () => {
  expectRejected(
    (directory) =>
      mutateTopology(directory, (topology) => {
        topology.routes[0].clusterId = "licensing-v1";
      }),
    "non-Orders public route",
    /only Orders/iu,
  );
});

test("checker rejects a cross-realm requester", () => {
  expectRejected(
    (directory) =>
      mutateTopology(directory, (topology) => {
        topology.tokenProfiles[0].realm = "commerce-admin";
      }),
    "cross-realm requester",
    /cross-realm/iu,
  );
});

test("checker rejects a document version/id mismatch", () => {
  expectRejected(
    (directory) =>
      mutateTopology(directory, (topology) => {
        topology.documents[0].documentId = "orders-v2";
      }),
    "document version/id mismatch",
    /documentId|clusterId|version/iu,
  );
});

test("checker rejects a downgraded transport protection", () => {
  expectRejected(
    (directory) =>
      mutateTopology(directory, (topology) => {
        topology.transportProfiles[2].protectedScheme = "http";
      }),
    "downgraded transport protection",
    /protectedScheme/iu,
  );
});

test("checker rejects a public catalogue listener", () => {
  expectRejected(
    (directory) =>
      mutateTopology(directory, (topology) => {
        topology.catalogue.listener = "public";
      }),
    "public catalogue listener",
    /catalogue\.listener/iu,
  );
});

test("checker rejects an extra private v2 RPC", () => {
  expectRejected(
    (directory) =>
      mutateText(
        directory,
        "../internal/v2/orders.proto",
        "  rpc CheckCurrentEntitlement(CheckCurrentEntitlementRequest)\n      returns (CheckCurrentEntitlementResponse);\n",
        "  rpc CheckCurrentEntitlement(CheckCurrentEntitlementRequest)\n      returns (CheckCurrentEntitlementResponse);\n  rpc GetCatalog(CheckCurrentEntitlementRequest) returns (CheckCurrentEntitlementResponse);\n",
      ),
    "extra private v2 RPC",
    /CheckCurrentEntitlement|Orders v2|rpc/iu,
  );
});

test("checker rejects private v2 field-number drift", () => {
  expectRejected(
    (directory) =>
      mutateText(
        directory,
        "../internal/v2/orders.proto",
        "  uint32 desired_revision = 4;",
        "  uint32 desired_revision = 5;",
      ),
    "private v2 field-number drift",
    /desired_revision must use field number 4/iu,
  );
});

test("checker rejects a private v2 namespace drift", () => {
  expectRejected(
    (directory) =>
      mutateText(
        directory,
        "../internal/v2/orders.proto",
        "Teck.Cloud.Commerce.Orders.V2",
        "Teck.Cloud.Commerce.Orders.V1",
      ),
    "private v2 namespace drift",
    /csharp_namespace|V2/iu,
  );
});

test("checker rejects a private v2 licensing message drift", () => {
  expectRejected(
    (directory) =>
      mutateText(directory, "../internal/v2/licensing.proto", "  string key_id = 7;\n", ""),
    "private v2 licensing message drift",
    /LicenseClaims|key_id/iu,
  );
});

test("checker rejects a delete operation on the customer gateway", () => {
  expectRejected(
    (directory) =>
      mutateText(
        directory,
        "customer.openapi.yaml",
        "  /v1/commerce/orders/{orderId}:\n    get:",
        '  /v1/commerce/orders/{orderId}:\n    delete:\n      operationId: deleteCommerceOrder\n      tags: [Customer orders]\n      x-required-permission: commerce.customer\n      responses:\n        "200":\n          description: Deleted\n    get:',
      ),
    "forbidden delete operation",
    /customer forbids delete on \/v1\/commerce\/orders\/\{orderId\}/u,
  );
});

test("checker rejects a consistently renamed public operation", () => {
  expectRejected(
    (directory) => {
      mutateText(
        directory,
        "customer.openapi.yaml",
        "operationId: getCommerceCatalog\n",
        "operationId: getCommerceCatalogRenamed\n",
      );
      mutateTopology(directory, (topology) => {
        const route = topology.routes.find(
          ({ operationId }) => operationId === "getCommerceCatalog",
        );
        assert.ok(route, "catalog route exists");
        route.operationId = "getCommerceCatalogRenamed";
      });
    },
    "consistently renamed public operation",
    /frozen public operation inventory|frozen operation/u,
  );
});

test("checker rejects a coordinated GET to POST method flip", () => {
  expectRejected(
    (directory) => {
      mutateOpenApi(directory, "admin.openapi.yaml", ({ paths }) => {
        const pathItem = paths["/v1/admin/commerce/tenants/{tenantId}/orders/{orderId}"];
        pathItem.post = pathItem.get;
        delete pathItem.get;
      });
      mutateTopology(directory, (topology) => {
        const route = topology.routes.find(
          ({ operationId }) => operationId === "getAdminCommerceOrder",
        );
        assert.ok(route, "admin order detail route exists");
        route.method = "POST";
      });
    },
    "coordinated GET to POST method flip",
    /frozen public operation inventory/u,
  );
});

test("checker rejects an operation without an operationId", () => {
  expectRejected(
    (directory) =>
      mutateOpenApi(directory, "customer.openapi.yaml", ({ paths }) => {
        delete paths["/v1/commerce/catalog"].get.operationId;
      }),
    "operation without an operationId",
    /customer operation GET \/v1\/commerce\/catalog must declare an operationId/u,
  );
});

test("checker rejects a non-bearer security scheme", () => {
  expectRejected(
    (directory) =>
      mutateOpenApi(directory, "admin.openapi.yaml", (document) => {
        document.components.securitySchemes.bearerAuth.scheme = "basic";
      }),
    "non-bearer security scheme",
    /bearerAuth[\s\S]*HTTP bearer semantics/u,
  );
});

test("checker rejects a changed frozen response status set", () => {
  expectRejected(
    (directory) =>
      mutateOpenApi(directory, "admin.openapi.yaml", ({ paths }) => {
        delete paths["/v1/admin/commerce/tenants/{tenantId}/orders"].get.responses["403"];
      }),
    "changed frozen response status set",
    /listAdminCommerceOrders[\s\S]*missing \["403"\]/u,
  );
});

test("checker rejects a document-level security downgrade on inherited operations", () => {
  expectRejected(
    (directory) =>
      mutateOpenApi(directory, "customer.openapi.yaml", (document) => {
        document.security = [];
      }),
    "document-level security downgrade",
    /getCommerceCatalog[\s\S]*document-level security[\s\S]*bearerAuth/u,
  );
});

test("checker rejects an operation removed from both inputs", () => {
  expectRejected(
    (directory) => {
      mutateOpenApi(directory, "customer.openapi.yaml", ({ paths }) => {
        delete paths["/v1/commerce/catalog"];
      });
      mutateTopology(directory, (topology) => {
        topology.routes = topology.routes.filter(
          ({ operationId }) => operationId !== "getCommerceCatalog",
        );
      });
    },
    "operation removed from both inputs",
    /frozen public operation inventory|frozen operation/u,
  );
});

test("checker rejects an extra security scheme on one operation", () => {
  expectRejected(
    (directory) =>
      mutateOpenApi(directory, "customer.openapi.yaml", ({ paths }) => {
        paths["/v1/commerce/basket"].get.security = [{ bearerAuth: [], apiKey: [] }];
      }),
    "extra operation security scheme",
    /getCommerceBasket[\s\S]*bearerAuth/u,
  );
});

test("checker rejects an operation with an empty security array", () => {
  expectRejected(
    (directory) =>
      mutateOpenApi(directory, "customer.openapi.yaml", ({ paths }) => {
        paths["/v1/commerce/orders"].get.security = [];
      }),
    "empty operation security array",
    /bearerAuth/u,
  );
});

test("checker rejects a streaming private v2 RPC", () => {
  expectRejected(
    (directory) =>
      mutateText(
        directory,
        "../internal/v2/orders.proto",
        "rpc CheckCurrentEntitlement(CheckCurrentEntitlementRequest)",
        "rpc CheckCurrentEntitlement(stream CheckCurrentEntitlementRequest)",
      ),
    "streaming private v2 RPC",
    /stream/u,
  );
});

test("checker rejects a Licensing v2 request/response swap", () => {
  expectRejected(
    (directory) =>
      mutateText(
        directory,
        "../internal/v2/licensing.proto",
        "  rpc GetCurrentLicense(GetCurrentLicenseRequest) returns (GetCurrentLicenseResponse);",
        "  rpc GetCurrentLicense(GetCurrentLicenseResponse) returns (GetCurrentLicenseRequest);",
      ),
    "Licensing v2 request/response swap",
    /GetCurrentLicenseRequest/u,
  );
});

test("checker rejects a missing v2 harness entry", () => {
  expectRejected(
    (directory) =>
      mutateText(
        directory,
        "Commerce.Contract.Protos.csproj",
        '    <Protobuf Include="../internal/v2/licensing.proto" GrpcServices="None"\n              OutputDir="$(IntermediateOutputPath)internal-v2" />\n',
        "",
      ),
    "missing licensing v2 harness entry",
    /contract harness compiles .*internal\/v2\/licensing\.proto/u,
  );
});

// Compiled contract proof. The protobuf text parser above only understands the
// declarations this contract uses, and generated .cs files can survive in a
// stale obj tree, so the real proof is the Google.Protobuf reflection
// descriptor of a freshly rebuilt assembly. A tiny console reader loads the
// harness assembly by reflection and prints its FileDescriptors as JSON; it
// never references a generated message type at compile time, so an omitted
// proto is reported as a missing descriptor instead of breaking the reader.
const DESCRIPTOR_READER_SOURCE = `using System.Reflection;
using System.Text.Json;
using Google.Protobuf.Reflection;

internal static class Program
{
    private static readonly string[] TypeNames =
    [
        "Teck.Cloud.Commerce.Orders.V1.GetCatalogRequest",
        "Teck.Cloud.Commerce.Licensing.V1.GetCurrentLicenseRequest",
        "Teck.Cloud.Commerce.Orders.V2.CheckCurrentEntitlementRequest",
        "Teck.Cloud.Commerce.Licensing.V2.GetCurrentLicenseRequest",
    ];

    private static void Main(string[] args)
    {
        var assemblyPath = args.Length > 0
            ? args[0]
            : Path.Combine(AppContext.BaseDirectory, "Commerce.Contract.Protos.dll");
        var assembly = Assembly.LoadFrom(Path.GetFullPath(assemblyPath));
        var reports = new List<object>();
        foreach (var typeName in TypeNames)
        {
            var type = assembly.GetType(typeName, throwOnError: false);
            var descriptor = type
                ?.GetProperty("Descriptor", BindingFlags.Public | BindingFlags.Static)
                ?.GetValue(null) as MessageDescriptor;
            if (descriptor is null)
            {
                reports.Add(new { typeName, missing = true });
                continue;
            }

            reports.Add(new { typeName, missing = false, file = DescribeFile(descriptor.File) });
        }

        Console.WriteLine(JsonSerializer.Serialize(reports));
    }

    private static object DescribeFile(FileDescriptor file) => new
    {
        package = file.Package,
        services = file.Services.Select(service => new
        {
            fullName = service.FullName,
            methods = service.Methods.Select(method => new
            {
                name = method.Name,
                inputType = "." + method.InputType.FullName,
                outputType = "." + method.OutputType.FullName,
                clientStreaming = method.IsClientStreaming,
                serverStreaming = method.IsServerStreaming,
            }).ToArray(),
        }).ToArray(),
        messages = AllMessages(file.MessageTypes).Select(message => new
        {
            name = message.Name,
            fullName = message.FullName,
            fields = message.Fields.InDeclarationOrder().Select(DescribeField).ToArray(),
        }).ToArray(),
        enums = AllEnums(file.EnumTypes, file.MessageTypes).Select(descriptor => new
        {
            name = descriptor.Name,
            fullName = descriptor.FullName,
            values = descriptor.Values.Select(value => new
            {
                name = value.Name,
                number = value.Number,
            }).ToArray(),
        }).ToArray(),
    };

    private static IEnumerable<MessageDescriptor> AllMessages(IEnumerable<MessageDescriptor> messages)
    {
        foreach (var message in messages)
        {
            yield return message;
            foreach (var nested in AllMessages(message.NestedTypes))
                yield return nested;
        }
    }

    private static IEnumerable<EnumDescriptor> AllEnums(
        IEnumerable<EnumDescriptor> enums,
        IEnumerable<MessageDescriptor> messages)
    {
        foreach (var descriptor in enums)
            yield return descriptor;
        foreach (var message in messages)
            foreach (var descriptor in AllEnums(message.EnumTypes, message.NestedTypes))
                yield return descriptor;
    }

    private static object DescribeField(FieldDescriptor field) => new
    {
        name = field.Name,
        number = field.FieldNumber,
        type = field.FieldType.ToString(),
        typeName = field.FieldType == FieldType.Message
            ? "." + field.MessageType.FullName
            : field.FieldType == FieldType.Enum
                ? "." + field.EnumType.FullName
                : null,
        repeated = field.IsRepeated,
        optional = field.ContainingOneof is { IsSynthetic: true },
        presence = field.HasPresence,
    };
}`;

function pinnedPackageVersion(packageName) {
  const props = fs.readFileSync(path.join(repoRoot, "Directory.Packages.props"), "utf8");
  const version = props.match(
    new RegExp(`<PackageVersion Include="${RegExp.escape(packageName)}" Version="([^"]+)" />`, "u"),
  )?.[1];
  assert.ok(version, `${packageName} must be pinned in Directory.Packages.props`);
  return version;
}

function writeDescriptorReader(parent, harnessProject, protobufVersion) {
  const readerDirectory = path.join(parent, "descriptor-reader");
  fs.mkdirSync(readerDirectory, { recursive: true });
  fs.writeFileSync(
    path.join(readerDirectory, "reader.csproj"),
    `<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net10.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
    <AssemblyName>CommerceDescriptorReader</AssemblyName>
    <NuGetAudit>false</NuGetAudit>
    <ManagePackageVersionsCentrally>false</ManagePackageVersionsCentrally>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="Google.Protobuf" Version="${protobufVersion}" />
    <ProjectReference Include="${path.resolve(harnessProject)}" />
  </ItemGroup>
</Project>
`,
  );
  fs.writeFileSync(path.join(readerDirectory, "Program.cs"), DESCRIPTOR_READER_SOURCE);
  return readerDirectory;
}

function buildProtobufContract(
  projectPath = path.join(contractRoot, "Commerce.Contract.Protos.csproj"),
) {
  const version = spawnSync("dotnet", ["--version"], { encoding: "utf8", timeout: 60_000 });
  assert.equal(
    version.error,
    undefined,
    "dotnet SDK is required to compile the contract protos; install the global.json SDK",
  );
  assert.equal(version.status, 0, version.stderr);
  assert.ok(
    fs.existsSync(path.join(path.dirname(projectPath), "packages.lock.json")),
    "the protobuf harness must keep a checked-in package lock",
  );
  const build = spawnSync(
    "dotnet",
    ["build", projectPath, "-p:RestoreLockedMode=true", "-t:Rebuild", "-nologo", "-v", "minimal"],
    {
      cwd: path.dirname(projectPath),
      encoding: "utf8",
      timeout: 600_000,
      maxBuffer: 32 * 1024 * 1024,
      env: { ...process.env, DOTNET_NOLOGO: "true", DOTNET_CLI_TELEMETRY_OPTOUT: "1" },
    },
  );
  assert.equal(build.status, 0, `protobuf compilation failed\n${build.stdout}${build.stderr}`);
}

function readCompiledDescriptors(readerDirectory, harnessAssembly) {
  const build = spawnSync(
    "dotnet",
    [
      "build",
      path.join(readerDirectory, "reader.csproj"),
      "-nologo",
      "-v",
      "minimal",
      "-p:NuGetAudit=false",
      "-p:RestoreIgnoreFailedSources=true",
    ],
    {
      cwd: readerDirectory,
      encoding: "utf8",
      timeout: 600_000,
      maxBuffer: 32 * 1024 * 1024,
      env: { ...process.env, DOTNET_NOLOGO: "true", DOTNET_CLI_TELEMETRY_OPTOUT: "1" },
    },
  );
  assert.equal(
    build.error,
    undefined,
    "dotnet SDK is required to read the compiled protobuf descriptors",
  );
  assert.equal(build.status, 0, `descriptor reader build failed\n${build.stdout}${build.stderr}`);
  const readerAssembly = path.join(
    readerDirectory,
    "bin",
    "Debug",
    "net10.0",
    "CommerceDescriptorReader.dll",
  );
  assert.ok(fs.existsSync(readerAssembly), "descriptor reader assembly exists after its build");
  assert.ok(
    fs.existsSync(harnessAssembly),
    `compiled harness assembly exists at ${harnessAssembly}`,
  );
  const run = spawnSync("dotnet", [readerAssembly, harnessAssembly], {
    cwd: readerDirectory,
    encoding: "utf8",
    timeout: 120_000,
    maxBuffer: 32 * 1024 * 1024,
    env: { ...process.env, DOTNET_NOLOGO: "true", DOTNET_CLI_TELEMETRY_OPTOUT: "1" },
  });
  assert.equal(run.status, 0, `descriptor reader failed\n${run.stdout}${run.stderr}`);
  const line = run.stdout.trim().split(/\r?\n/u).at(-1);
  assert.ok(line, "descriptor reader emitted a JSON report");
  return JSON.parse(line);
}

const ORDERS_V2_METHODS = [
  {
    name: "CheckCurrentEntitlement",
    inputType: ".teck.cloud.commerce.orders.v2.CheckCurrentEntitlementRequest",
    outputType: ".teck.cloud.commerce.orders.v2.CheckCurrentEntitlementResponse",
    clientStreaming: false,
    serverStreaming: false,
  },
];
const LICENSING_V2_METHODS = [
  {
    name: "GetCurrentLicense",
    inputType: ".teck.cloud.commerce.licensing.v2.GetCurrentLicenseRequest",
    outputType: ".teck.cloud.commerce.licensing.v2.GetCurrentLicenseResponse",
    clientStreaming: false,
    serverStreaming: false,
  },
  {
    name: "VerifyLicense",
    inputType: ".teck.cloud.commerce.licensing.v2.VerifyLicenseRequest",
    outputType: ".teck.cloud.commerce.licensing.v2.VerifyLicenseResponse",
    clientStreaming: false,
    serverStreaming: false,
  },
];
const LICENSING_V2_MESSAGES = [
  "GetCurrentLicenseRequest",
  "GetCurrentLicenseResponse",
  "LicenseClaims",
  "LicenseEnvelope",
  "VerifyLicenseRequest",
  "VerifyLicenseResponse",
];

function descriptorFileFor(report, { packageName, typeName, description }) {
  const entry = report.find((candidate) => candidate.typeName === typeName);
  const file = entry && entry.missing === false ? entry.file : null;
  assert.ok(
    file,
    `compiled contract ${packageName} is missing its descriptor: the compiled assembly could not resolve message type ${typeName}, so ${description} cannot be inspected`,
  );
  assert.equal(
    file.package,
    packageName,
    `compiled message type ${typeName} must belong to package ${packageName}; found ${file.package}`,
  );
  return file;
}

function assertCompiledService(file, serviceFullName, expectedMethods) {
  assert.deepEqual(
    file.services.map((service) => service.fullName),
    [serviceFullName],
    `compiled ${file.package} must declare exactly the ${serviceFullName} service; found ${JSON.stringify(file.services.map((service) => service.fullName))}`,
  );
  assert.deepEqual(
    file.services[0].methods,
    expectedMethods,
    `compiled ${file.package} service ${serviceFullName} must expose exactly ${expectedMethods.map((method) => `${method.name}(${method.inputType}) returns (${method.outputType})`).join(", ")} as unary calls; found ${JSON.stringify(file.services[0].methods)}`,
  );
}

function assertCompiledDeclarationSet(actual, expected, kind, packageName) {
  const observed = [...actual].sort();
  const wanted = [...expected].sort();
  assert.deepEqual(
    observed,
    wanted,
    `compiled ${packageName} must declare exactly the ${kind} ${JSON.stringify(wanted)}; found ${JSON.stringify(observed)}`,
  );
}

function normalizeDescriptorField(field, packageName) {
  const ownPrefix = `.${packageName}.`;
  return {
    ...field,
    typeName: field.typeName?.startsWith(ownPrefix)
      ? field.typeName.slice(ownPrefix.length)
      : field.typeName,
  };
}

function assertPreservesV1FieldList(v2File, v1File, messageName) {
  const v2Message = v2File.messages.find((message) => message.name === messageName);
  const v1Message = v1File.messages.find((message) => message.name === messageName);
  assert.ok(v2Message, `compiled ${v2File.package} must declare message ${messageName}`);
  assert.ok(v1Message, `compiled ${v1File.package} must declare the v1 message ${messageName}`);
  const v2Fields = v2Message.fields.map((field) => normalizeDescriptorField(field, v2File.package));
  const v1Fields = v1Message.fields.map((field) => normalizeDescriptorField(field, v1File.package));
  assert.equal(
    v2Fields.length,
    v1Fields.length,
    `compiled ${v2File.package} ${messageName} must preserve every v1 field; v2 declares ${v2Fields.length} fields but v1 declares ${v1Fields.length}`,
  );
  for (const [index, v1Field] of v1Fields.entries()) {
    const v2Field = v2Fields[index];
    assert.equal(
      v2Field.name,
      v1Field.name,
      `compiled ${v2File.package} ${messageName} field ${index + 1} must preserve the v1 name ${v1Field.name}; found ${v2Field.name}`,
    );
    assert.deepEqual(
      v2Field,
      v1Field,
      `compiled ${v2File.package} ${messageName}.${v2Field.name} must preserve the v1 field contract (number ${v1Field.number}, type ${v1Field.type}, repeated ${v1Field.repeated}, optional ${v1Field.optional}, presence ${v1Field.presence}); found ${JSON.stringify(v2Field)}`,
    );
  }
}

function assertPreservesV1EnumValues(v2File, v1File, enumName) {
  const v2Enum = v2File.enums.find((descriptor) => descriptor.name === enumName);
  const v1Enum = v1File.enums.find((descriptor) => descriptor.name === enumName);
  assert.ok(v2Enum, `compiled ${v2File.package} must declare enum ${enumName}`);
  assert.ok(v1Enum, `compiled ${v1File.package} must declare the v1 enum ${enumName}`);
  assert.deepEqual(
    v2Enum.values,
    v1Enum.values,
    `compiled ${v2File.package} ${enumName} must preserve the v1 enum values ${JSON.stringify(v1Enum.values)}; found ${JSON.stringify(v2Enum.values)}`,
  );
}

function assertCompiledV2Contract(report) {
  const ordersV2 = descriptorFileFor(report, {
    packageName: "teck.cloud.commerce.orders.v2",
    typeName: "Teck.Cloud.Commerce.Orders.V2.CheckCurrentEntitlementRequest",
    description: "service Orders with its CheckCurrentEntitlement method",
  });
  const licensingV2 = descriptorFileFor(report, {
    packageName: "teck.cloud.commerce.licensing.v2",
    typeName: "Teck.Cloud.Commerce.Licensing.V2.GetCurrentLicenseRequest",
    description: "service Licensing with GetCurrentLicense and VerifyLicense",
  });
  const ordersV1 = descriptorFileFor(report, {
    packageName: "teck.cloud.commerce.orders.v1",
    typeName: "Teck.Cloud.Commerce.Orders.V1.GetCatalogRequest",
    description: "the compiled v1 Orders message contract",
  });
  const licensingV1 = descriptorFileFor(report, {
    packageName: "teck.cloud.commerce.licensing.v1",
    typeName: "Teck.Cloud.Commerce.Licensing.V1.GetCurrentLicenseRequest",
    description: "the compiled v1 Licensing message contract",
  });

  assertCompiledService(ordersV2, "teck.cloud.commerce.orders.v2.Orders", ORDERS_V2_METHODS);
  assertCompiledService(
    licensingV2,
    "teck.cloud.commerce.licensing.v2.Licensing",
    LICENSING_V2_METHODS,
  );
  assert.equal(
    ordersV2.services.flatMap((service) => service.methods).length +
      licensingV2.services.flatMap((service) => service.methods).length,
    3,
    "compiled v2 contracts must expose exactly three unary methods across orders.v2 and licensing.v2",
  );
  assertCompiledDeclarationSet(
    ordersV2.messages.map((message) => message.name),
    ["CheckCurrentEntitlementRequest", "CheckCurrentEntitlementResponse"],
    "messages",
    ordersV2.package,
  );
  assertCompiledDeclarationSet(
    licensingV2.messages.map((message) => message.name),
    LICENSING_V2_MESSAGES,
    "messages",
    licensingV2.package,
  );
  assertCompiledDeclarationSet(
    ordersV2.enums.map((descriptor) => descriptor.name),
    [],
    "enums",
    ordersV2.package,
  );
  assertCompiledDeclarationSet(
    licensingV2.enums.map((descriptor) => descriptor.name),
    ["RejectionCode", "Tier"],
    "enums",
    licensingV2.package,
  );
  for (const messageName of ["CheckCurrentEntitlementRequest", "CheckCurrentEntitlementResponse"])
    assertPreservesV1FieldList(ordersV2, ordersV1, messageName);
  for (const messageName of LICENSING_V2_MESSAGES)
    assertPreservesV1FieldList(licensingV2, licensingV1, messageName);
  for (const enumName of ["RejectionCode", "Tier"])
    assertPreservesV1EnumValues(licensingV2, licensingV1, enumName);
}

function writeIncompleteLicensingV2Harness() {
  const parent = fs.mkdtempSync(path.join(os.tmpdir(), "teck-commerce-descriptor-incomplete-"));
  const contract = path.join(parent, "contract");
  const internal = path.join(parent, "internal", "v2");
  fs.mkdirSync(contract, { recursive: true });
  fs.mkdirSync(internal, { recursive: true });
  for (const file of ["orders.proto", "licensing.proto"]) {
    fs.copyFileSync(path.join(contractRoot, file), path.join(contract, file));
    fs.copyFileSync(path.join(commerceRoot, "internal", "v2", file), path.join(internal, file));
  }
  for (const file of [
    "Directory.Build.props",
    "Directory.Packages.props",
    "stylecop.json",
    "nuget.config",
    "global.json",
  ])
    fs.copyFileSync(path.join(repoRoot, file), path.join(parent, file));
  fs.copyFileSync(
    path.join(contractRoot, "packages.lock.json"),
    path.join(contract, "packages.lock.json"),
  );
  const project = fs.readFileSync(
    path.join(contractRoot, "Commerce.Contract.Protos.csproj"),
    "utf8",
  );
  const withoutLicensing = project.replace(
    '    <Protobuf Include="../internal/v2/licensing.proto" GrpcServices="None"\n              OutputDir="$(IntermediateOutputPath)internal-v2" />\n',
    "",
  );
  assert.notEqual(
    withoutLicensing,
    project,
    "the incomplete harness must omit the licensing v2 proto from the compiled project",
  );
  fs.writeFileSync(path.join(contract, "Commerce.Contract.Protos.csproj"), withoutLicensing);
  return { parent, project: path.join(contract, "Commerce.Contract.Protos.csproj") };
}

function compiledHarnessAssembly(projectPath) {
  return path.join(
    path.dirname(projectPath),
    "bin",
    "Debug",
    "net10.0",
    "Commerce.Contract.Protos.dll",
  );
}

test("protobuf contract compiles with locked restore and exposes the frozen v2 descriptors", () => {
  buildProtobufContract();
  const temporary = fs.mkdtempSync(path.join(os.tmpdir(), "teck-commerce-descriptor-"));
  try {
    const readerDirectory = writeDescriptorReader(
      temporary,
      path.join(contractRoot, "Commerce.Contract.Protos.csproj"),
      pinnedPackageVersion("Google.Protobuf"),
    );
    const report = readCompiledDescriptors(
      readerDirectory,
      compiledHarnessAssembly(path.join(contractRoot, "Commerce.Contract.Protos.csproj")),
    );
    assertCompiledV2Contract(report);
  } finally {
    fs.rmSync(temporary, { recursive: true, force: true });
  }
});

test("checker rejects a fresh build that omits the licensing v2 descriptor", () => {
  const incomplete = writeIncompleteLicensingV2Harness();
  const temporary = fs.mkdtempSync(path.join(os.tmpdir(), "teck-commerce-descriptor-negative-"));
  try {
    buildProtobufContract(incomplete.project);
    const readerDirectory = writeDescriptorReader(
      temporary,
      incomplete.project,
      pinnedPackageVersion("Google.Protobuf"),
    );
    const report = readCompiledDescriptors(
      readerDirectory,
      compiledHarnessAssembly(incomplete.project),
    );
    let failure;
    try {
      assertCompiledV2Contract(report);
    } catch (error) {
      failure = error;
    }
    assert.ok(
      failure,
      "an omitted licensing v2 proto must fail at the compiled descriptor assertion, not at a missing file",
    );
    assert.match(
      failure.message,
      /teck\.cloud\.commerce\.licensing\.v2/u,
      "the descriptor diagnostic names the missing licensing v2 package",
    );
    assert.match(
      failure.message,
      /service Licensing with GetCurrentLicense and VerifyLicense/u,
      "the descriptor diagnostic names the missing Licensing service",
    );
    assert.doesNotMatch(
      failure.message,
      /must exist after dotnet build|ENOENT|no such file/iu,
      "the descriptor failure is not a generated-file check",
    );
  } finally {
    fs.rmSync(temporary, { recursive: true, force: true });
    fs.rmSync(incomplete.parent, { recursive: true, force: true });
  }
});
