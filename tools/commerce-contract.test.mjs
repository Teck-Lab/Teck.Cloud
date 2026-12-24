import assert from "node:assert/strict";
import { spawnSync } from "node:child_process";
import { createHash } from "node:crypto";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import test from "node:test";
import { fileURLToPath, pathToFileURL } from "node:url";
import { parse, stringify } from "yaml";

import {
  assertCommerceSuccessBody,
  commerceStructureDigest,
  verifyCommerceContract,
} from "./verify-commerce-contract.mjs";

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

function runVerifier(root, internalRoot = path.resolve(root, "../internal/v2"), args = []) {
  return spawnSync(process.execPath, [verifier, ...args], {
    encoding: "utf8",
    env: {
      ...process.env,
      TECK_COMMERCE_CONTRACT_ROOT: root,
      TECK_COMMERCE_INTERNAL_V2_ROOT: internalRoot,
    },
    timeout: 120_000,
  });
}

// Published structure digests are the test-side copy of the verifier pins. The
// tests compute the projection through the verifier's exported digest so both
// copies stay byte-identical without reimplementing the projection here.
const CUSTOMER_STRUCTURE_SHA256 =
  "33e0448427f38beb88af62933580e46284c46a2d1a6af0d2b05271fea271bc8d";
const ADMIN_STRUCTURE_SHA256 = "321df8d16aafc210e7314ad3d7ceea2f638a6d974d90d28561c7eced6cdf3d00";
const PUBLISHED_STRUCTURE_DIGESTS = {
  "customer.openapi.yaml": CUSTOMER_STRUCTURE_SHA256,
  "admin.openapi.yaml": ADMIN_STRUCTURE_SHA256,
};

// The structural freeze rejects every alternative OpenAPI example value. A few
// semantic tests deliberately build a coherent alternative contract (pairing a
// mutated fixture with the matching OpenAPI example) to prove the lifecycle
// checker does not over-constrain a valid state. Those tests pass the variant's
// approved-path-only digests to the imported validator in memory, so every
// semantic assertion is still exercised while the CLI keeps the published pins
// strict.
function structureDigestOf(root, file) {
  return commerceStructureDigest(parse(fs.readFileSync(path.join(root, file), "utf8")), file);
}

function structureDigestsForFixture(root) {
  return new Map(
    Object.keys(PUBLISHED_STRUCTURE_DIGESTS).map((document) => [
      document,
      structureDigestOf(root, document),
    ]),
  );
}

function expectStructureVariantAccepted(contract) {
  const summary = verifyCommerceContract({
    root: contract.root,
    internalRoot: contract.internalRoot,
    structureDigests: structureDigestsForFixture(contract.root),
  });
  assert.equal(summary.fixtures, 36, "the accepted fixture variant validates all 36 fixtures");
  assert.equal(summary.licenseMatrix, true, "the accepted fixture variant validates the matrix");
  assert.equal(summary.operations, 10, "the accepted fixture variant validates ten operations");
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
    assert.doesNotMatch(
      result.stderr,
      /\bTypeError\b/u,
      `${label} reports an assertion, not a TypeError`,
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
    expectStructureVariantAccepted(contract);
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
      expectStructureVariantAccepted(contract);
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
      destination === "201 problem+json"
        ? /createCommerceOrder[\s\S]*201 success content must be exactly the frozen success media type application\/json[\s\S]*additional media types \["application\/problem\+json"\]/u
        : /createCommerceOrder 201 application\/json paidReplay must reference PaidCheckoutReplay/u,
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

test("checker rejects drift in the published v1 retained descriptor baseline", () => {
  expectRejected(
    (directory) =>
      mutateText(
        directory,
        "orders.proto",
        "message CheckCurrentEntitlementRequest {\n  string tenant_id = 1;",
        "message CheckCurrentEntitlementRequest {\n  bytes tenant_id = 1;",
      ),
    "published v1 retained message drift",
    /orders\.proto CheckCurrentEntitlementRequest must match the published v1 contract at commit 32e6421d7595582600ceaa9411bc26454ee966d3/u,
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

test("checker rejects a duplicate edge topology member with escaped spelling", () => {
  expectRejected(
    (directory) =>
      mutateText(
        directory,
        "edge-topology.json",
        '"schemaVersion": 1,',
        '"schemaVersion": 1, "schema\\u0056ersion": 1,',
      ),
    "duplicate topology member",
    /edge-topology\.json: duplicate member at \/schemaVersion/u,
  );
});

test("checker rejects a duplicate root edge topology member", () => {
  expectRejected(
    (directory) =>
      mutateText(
        directory,
        "edge-topology.json",
        '"schemaVersion": 1,',
        '"schemaVersion": 1, "schemaVersion": 1,',
      ),
    "plain duplicate root topology member",
    /edge-topology\.json: duplicate member at \/schemaVersion/u,
  );
});

test("checker rejects a nested duplicate edge topology member by array pointer", () => {
  expectRejected(
    (directory) =>
      mutateText(
        directory,
        "edge-topology.json",
        '"operationId": "getCommerceCatalog",',
        '"operationId": "getCommerceCatalog", "operationId": "getCommerceCatalog",',
      ),
    "nested duplicate topology member",
    /edge-topology\.json: duplicate member at \/routes\/0\/operationId/u,
  );
});

test("checker rejects a nested duplicate edge route method", () => {
  expectRejected(
    (directory) =>
      mutateText(
        directory,
        "edge-topology.json",
        '"method": "GET",',
        '"method": "GET", "method": "GET",',
      ),
    "nested duplicate route method",
    /edge-topology\.json: duplicate member at \/routes\/0\/method/u,
  );
});

test("checker rejects invalid edge topology syntax before duplicate diagnostics", () => {
  expectRejected(
    (directory) =>
      mutateText(
        directory,
        "edge-topology.json",
        '"schemaVersion": 1,',
        '"schemaVersion": 1, "schemaVersion": 1, "syntax": [},',
      ),
    "duplicate root member followed by invalid syntax",
    /edge-topology\.json: invalid JSON/u,
  );
});

test("checker rejects invalid edge topology syntax before validation", () => {
  for (const [label, from, to] of [
    ["leading-zero number", '"schemaVersion": 1,', '"schemaVersion": 01,'],
    ["unterminated string", '"schemaVersion": 1,', '"schemaVersion": "1,'],
    ["trailing token", '"schemaVersion": 1,', '"schemaVersion": 1, trailing'],
  ])
    expectRejected(
      (directory) => mutateText(directory, "edge-topology.json", from, to),
      `invalid topology syntax (${label})`,
      /edge-topology\.json: invalid JSON/u,
    );
});

test("checker rejects every non-object edge topology section with context", () => {
  expectRejected(
    (directory) =>
      mutateText(
        directory,
        "edge-topology.json",
        fs.readFileSync(path.join(directory, "edge-topology.json"), "utf8"),
        "null",
      ),
    "null topology root",
    /edge-topology\.json must be an object/u,
  );
  for (const [label, mutate, expectedDiagnostic] of [
    [
      "null topology document",
      (topology) => {
        topology.documents[0] = null;
      },
      /edge-topology\.json documents\[0\] must be an object/u,
    ],
    [
      "null topology route",
      (topology) => {
        topology.routes[0] = null;
      },
      /edge-topology\.json routes\[0\] must be an object/u,
    ],
    [
      "null topology token profile",
      (topology) => {
        topology.tokenProfiles[0] = null;
      },
      /edge-topology\.json tokenProfiles\[0\] must be an object/u,
    ],
    [
      "null topology transport profile",
      (topology) => {
        topology.transportProfiles[0] = null;
      },
      /edge-topology\.json transportProfiles\[0\] must be an object/u,
    ],
    [
      "null topology catalogue",
      (topology) => {
        topology.catalogue = null;
      },
      /edge-topology\.json catalogue must be an object/u,
    ],
  ])
    expectRejected((directory) => mutateTopology(directory, mutate), label, expectedDiagnostic);
});

test("checker rejects non-string edge route method and path values", () => {
  for (const [field, expectedDiagnostic] of [
    ["method", /edge-topology\.json routes\[0\] method must be a string/u],
    ["path", /edge-topology\.json routes\[0\] path must be a string/u],
  ])
    expectRejected(
      (directory) =>
        mutateTopology(directory, (topology) => {
          topology.routes[0][field] = 7;
        }),
      `non-string edge route ${field}`,
      expectedDiagnostic,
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

// Spec model of the per-operation error allowlist. The global Problem table
// alone admits every globally valid pair; the edge preserves a dependency
// Problem only when the matched operation declares both the status and the
// code, and fails closed as 503 dependency_unavailable otherwise.
const MODEL_PROBLEM_STATUSES = new Map([
  ["invalid_request", 400],
  ["unauthenticated", 401],
  ["forbidden", 403],
  ["not_found", 404],
  ["idempotency_conflict", 409],
  ["stale_revision", 409],
  ["invalid_transition", 409],
  ["unsupported_option", 422],
  ["dependency_unavailable", 503],
]);
const MODEL_OPERATION_ERROR_CODES = new Map([
  [
    "getCommerceCatalog",
    { 401: ["unauthenticated"], 403: ["forbidden"], 503: ["dependency_unavailable"] },
  ],
  [
    "getCommerceBasket",
    { 401: ["unauthenticated"], 403: ["forbidden"], 503: ["dependency_unavailable"] },
  ],
  [
    "putCommerceBasket",
    {
      400: ["invalid_request"],
      401: ["unauthenticated"],
      403: ["forbidden"],
      409: ["stale_revision"],
      422: ["unsupported_option"],
      503: ["dependency_unavailable"],
    },
  ],
  [
    "listCommerceOrders",
    {
      400: ["invalid_request"],
      401: ["unauthenticated"],
      403: ["forbidden"],
      404: ["not_found"],
      503: ["dependency_unavailable"],
    },
  ],
  [
    "createCommerceOrder",
    {
      400: ["invalid_request"],
      401: ["unauthenticated"],
      403: ["forbidden"],
      404: ["not_found"],
      409: ["idempotency_conflict", "invalid_transition", "stale_revision"],
      503: ["dependency_unavailable"],
    },
  ],
  [
    "getCommerceOrder",
    {
      400: ["invalid_request"],
      401: ["unauthenticated"],
      403: ["forbidden"],
      404: ["not_found"],
      503: ["dependency_unavailable"],
    },
  ],
  [
    "listAdminCommerceOrders",
    {
      400: ["invalid_request"],
      401: ["unauthenticated"],
      403: ["forbidden"],
      404: ["not_found"],
      503: ["dependency_unavailable"],
    },
  ],
  [
    "getAdminCommerceOrder",
    {
      400: ["invalid_request"],
      401: ["unauthenticated"],
      403: ["forbidden"],
      404: ["not_found"],
      503: ["dependency_unavailable"],
    },
  ],
  [
    "decideAdminCommerceOrder",
    {
      400: ["invalid_request"],
      401: ["unauthenticated"],
      403: ["forbidden"],
      404: ["not_found"],
      409: ["invalid_transition", "stale_revision"],
      503: ["dependency_unavailable"],
    },
  ],
  [
    "recordAdminPlacementEvidence",
    {
      400: ["invalid_request"],
      401: ["unauthenticated"],
      403: ["forbidden"],
      404: ["not_found"],
      409: ["invalid_transition", "stale_revision"],
      503: ["dependency_unavailable"],
    },
  ],
]);
const MODEL_FAIL_CLOSED = { httpStatus: 503, code: "dependency_unavailable" };

function modelOperationProblem(operationId, httpStatus, code) {
  if (MODEL_PROBLEM_STATUSES.get(code) !== httpStatus) return MODEL_FAIL_CLOSED;
  const allowlist = MODEL_OPERATION_ERROR_CODES.get(operationId);
  if (!allowlist?.[String(httpStatus)]?.includes(code)) return MODEL_FAIL_CLOSED;
  return { httpStatus, code };
}

test("operation error allowlist preserves declared pairs and fails closed on the wrong operation", () => {
  assert.equal(MODEL_OPERATION_ERROR_CODES.size, 10, "the model covers the ten frozen operations");
  for (const code of ["idempotency_conflict", "stale_revision", "invalid_transition"])
    assert.equal(
      MODEL_PROBLEM_STATUSES.get(code),
      409,
      `${code} is globally valid at 409, so a rejection proves the operation allowlist decides`,
    );

  assert.deepEqual(
    modelOperationProblem("putCommerceBasket", 409, "stale_revision"),
    { httpStatus: 409, code: "stale_revision" },
    "putCommerceBasket preserves its declared 409 stale_revision",
  );
  assert.deepEqual(
    modelOperationProblem("putCommerceBasket", 409, "idempotency_conflict"),
    MODEL_FAIL_CLOSED,
    "putCommerceBasket fails closed on the globally valid but operation-disallowed 409 idempotency_conflict",
  );

  for (const code of ["idempotency_conflict", "stale_revision", "invalid_transition"])
    assert.deepEqual(
      modelOperationProblem("createCommerceOrder", 409, code),
      { httpStatus: 409, code },
      `createCommerceOrder preserves its declared 409 ${code}`,
    );

  for (const operationId of ["decideAdminCommerceOrder", "recordAdminPlacementEvidence"])
    for (const code of ["stale_revision", "invalid_transition"])
      assert.deepEqual(
        modelOperationProblem(operationId, 409, code),
        { httpStatus: 409, code },
        `${operationId} preserves its declared 409 ${code}`,
      );

  assert.deepEqual(
    modelOperationProblem("getCommerceCatalog", 404, "not_found"),
    MODEL_FAIL_CLOSED,
    "getCommerceCatalog fails closed on 404 not_found because it declares no 404",
  );
});

// Spec model of the success and Problem forwarding rules. Section 5.6 and the
// frozen failClosed extension require the malformed/Problem-body rule to run
// before the declared success status/media check, and require a Problem body's
// `status` to equal the actual HTTP status before any code allowlist decides.
const MODEL_SUCCESS_MEDIA_TYPE = "application/json";
const MODEL_PROBLEM_MEDIA_TYPE = "application/problem+json";
const MODEL_SUCCESS_RESPONSES = new Map([
  ["getCommerceCatalog", { status: 200, mediaType: "application/json" }],
  ["getCommerceBasket", { status: 200, mediaType: "application/json" }],
  ["putCommerceBasket", { status: 200, mediaType: "application/json" }],
  ["listCommerceOrders", { status: 200, mediaType: "application/json" }],
  ["createCommerceOrder", { status: 201, mediaType: "application/json" }],
  ["getCommerceOrder", { status: 200, mediaType: "application/json" }],
  ["listAdminCommerceOrders", { status: 200, mediaType: "application/json" }],
  ["getAdminCommerceOrder", { status: 200, mediaType: "application/json" }],
  ["decideAdminCommerceOrder", { status: 200, mediaType: "application/json" }],
  ["recordAdminPlacementEvidence", { status: 200, mediaType: "application/json" }],
]);

function modelProblemErrors(problem) {
  if (problem === null || typeof problem !== "object" || Array.isArray(problem)) return ["body"];
  const errors = [];
  if (typeof problem.type !== "string" || problem.type.length === 0) errors.push("type");
  if (typeof problem.title !== "string" || problem.title.length === 0) errors.push("title");
  if (![...MODEL_PROBLEM_STATUSES.values()].includes(problem.status)) errors.push("status");
  if (!MODEL_PROBLEM_STATUSES.has(problem.code)) errors.push("code");
  if (
    problem.detail !== undefined &&
    (typeof problem.detail !== "string" || problem.detail.length > 1024)
  )
    errors.push("detail");
  if (
    problem.instance !== undefined &&
    (typeof problem.instance !== "string" || problem.instance.length > 512)
  )
    errors.push("instance");
  return errors;
}

function modelLooksLikeProblem(value) {
  return (
    value !== null &&
    typeof value === "object" &&
    !Array.isArray(value) &&
    ["type", "title", "status", "code"].every((key) => Object.hasOwn(value, key))
  );
}

function modelSuccessOutcome(document, operation, httpStatus, mediaType, body) {
  const frozen = MODEL_SUCCESS_RESPONSES.get(operation.operationId);
  if (!frozen) return MODEL_FAIL_CLOSED;
  // The malformed/Problem-body rule runs first: a Problem body is never a
  // success, even when the status and media type are declared.
  if (modelLooksLikeProblem(body)) return MODEL_FAIL_CLOSED;
  if (httpStatus !== frozen.status) return MODEL_FAIL_CLOSED;
  if (mediaType !== frozen.mediaType) return MODEL_FAIL_CLOSED;
  try {
    assertCommerceSuccessBody(
      document,
      operation,
      httpStatus,
      mediaType,
      body,
      `${operation.operationId} ${httpStatus} ${mediaType} success body`,
    );
  } catch (error) {
    if (error instanceof assert.AssertionError) return MODEL_FAIL_CLOSED;
    throw error;
  }
  return { httpStatus, mediaType };
}

function modelErrorOutcome(operationId, httpStatus, mediaType, problem) {
  const allowlist = MODEL_OPERATION_ERROR_CODES.get(operationId);
  if (!allowlist?.[String(httpStatus)]) return MODEL_FAIL_CLOSED;
  if (mediaType !== MODEL_PROBLEM_MEDIA_TYPE) return MODEL_FAIL_CLOSED;
  if (modelProblemErrors(problem).length > 0) return MODEL_FAIL_CLOSED;
  if (problem.status !== httpStatus) return MODEL_FAIL_CLOSED;
  if (!allowlist[String(httpStatus)].includes(problem.code)) return MODEL_FAIL_CLOSED;
  return { httpStatus, mediaType, code: problem.code };
}

const HTTP_METHOD_NAMES = ["get", "put", "post", "delete", "patch", "head", "options", "trace"];

function operationById(document, operationId) {
  for (const pathItem of Object.values(document.paths ?? {})) {
    for (const method of HTTP_METHOD_NAMES) {
      const operation = pathItem?.[method];
      if (operation?.operationId === operationId) return operation;
    }
  }
  assert.fail(`OpenAPI operation ${operationId} exists`);
}

test("success and Problem forwarding applies the malformed and Problem-body rules first", async (t) => {
  const customer = parse(fs.readFileSync(path.join(contractRoot, "customer.openapi.yaml"), "utf8"));
  const admin = parse(fs.readFileSync(path.join(contractRoot, "admin.openapi.yaml"), "utf8"));
  const createOrder = operationById(customer, "createCommerceOrder");
  const decideOrder = operationById(admin, "decideAdminCommerceOrder");
  const checkout = customer.components.examples.CreatedSharedCheckout.value;
  const approvedOrder = admin.components.examples.AdminOrderApproved.value;
  const { checkoutUrl, ...withoutCheckoutUrl } = checkout;
  const wrongRevision = { ...checkout, order: { ...checkout.order, revision: "1" } };
  const withoutOrder = { checkoutUrl };
  const notFound = {
    type: "https://api.teck.cloud/problems/not-found",
    title: "Resource not available",
    status: 404,
    code: "not_found",
    detail: "The resource does not exist or is not visible to this principal.",
  };

  await t.test("the checked-in checkout and approved staff examples match their mounts", () => {
    assert.deepEqual(
      modelSuccessOutcome(customer, createOrder, 201, MODEL_SUCCESS_MEDIA_TYPE, checkout),
      { httpStatus: 201, mediaType: MODEL_SUCCESS_MEDIA_TYPE },
      "the checked-in checkout example matches the mounted CreateOrderResponse schema",
    );
    assert.deepEqual(
      modelSuccessOutcome(admin, decideOrder, 200, "application/json", approvedOrder),
      { httpStatus: 200, mediaType: "application/json" },
      "the checked-in approved order example matches the mounted AdminOrder schema",
    );
  });

  await t.test(
    "a Problem-shaped body in a declared success fails closed only on the Problem predicate",
    () => {
      const neutralCheckoutSchema = {
        type: "object",
        required: ["order", "checkoutUrl"],
        properties: {
          order: { type: "object" },
          checkoutUrl: { type: ["string", "null"] },
        },
        additionalProperties: true,
      };
      const problemCheckoutOperation = {
        ...createOrder,
        responses: {
          ...createOrder.responses,
          201: {
            description: "Neutral additive checkout success for the Problem-body case",
            content: { "application/json": { schema: neutralCheckoutSchema } },
          },
        },
      };
      const problemCheckout = {
        ...checkout,
        type: "https://api.teck.cloud/problems/not-found",
        title: "Resource not available",
        status: 404,
        code: "not_found",
        detail: "Benign Problem-shaped members added in memory only.",
      };
      assert.doesNotThrow(
        () =>
          assertCommerceSuccessBody(
            customer,
            problemCheckoutOperation,
            201,
            "application/json",
            problemCheckout,
            "Problem-shaped checkout",
          ),
        "the additive success schema accepts the Problem-shaped checkout",
      );
      assert.equal(
        modelLooksLikeProblem(problemCheckout),
        true,
        "the body carries every Problem member, so the Problem-body predicate applies",
      );
      assert.deepEqual(
        modelSuccessOutcome(
          customer,
          problemCheckoutOperation,
          201,
          "application/json",
          problemCheckout,
        ),
        MODEL_FAIL_CLOSED,
        "only the Problem-body predicate rejects an otherwise valid declared success",
      );
      assert.deepEqual(
        modelSuccessOutcome(customer, problemCheckoutOperation, 201, "application/json", checkout),
        { httpStatus: 201, mediaType: "application/json" },
        "the same schema without Problem members passes the model",
      );
    },
  );

  await t.test("an undeclared success status fails closed after direct validation succeeds", () => {
    const dualStatusOperation = {
      ...createOrder,
      responses: { ...createOrder.responses, 200: createOrder.responses["201"] },
    };
    assert.doesNotThrow(
      () =>
        assertCommerceSuccessBody(
          customer,
          dualStatusOperation,
          200,
          "application/json",
          checkout,
          "checkout success mounted at 200",
        ),
      "the cloned operation mounts the checked-in checkout success at 200",
    );
    assert.equal(modelLooksLikeProblem(checkout), false, "the checkout body is not a Problem");
    assert.equal(
      MODEL_SUCCESS_RESPONSES.get(createOrder.operationId).status,
      201,
      "the frozen model declares only the 201 success status",
    );
    assert.deepEqual(
      modelSuccessOutcome(customer, dualStatusOperation, 200, "application/json", checkout),
      MODEL_FAIL_CLOSED,
      "only the frozen success-status check rejects the 200 clone",
    );
  });

  await t.test(
    "an undeclared success media type fails closed after direct validation succeeds",
    () => {
      const dualMediaOperation = {
        ...createOrder,
        responses: {
          ...createOrder.responses,
          201: {
            ...createOrder.responses["201"],
            content: {
              ...createOrder.responses["201"].content,
              "text/plain": createOrder.responses["201"].content["application/json"],
            },
          },
        },
      };
      assert.doesNotThrow(
        () =>
          assertCommerceSuccessBody(
            customer,
            dualMediaOperation,
            201,
            "text/plain",
            checkout,
            "checkout success mounted as text/plain",
          ),
        "the cloned operation mounts the checkout success schema as text/plain",
      );
      assert.equal(modelLooksLikeProblem(checkout), false, "the checkout body is not a Problem");
      assert.equal(
        MODEL_SUCCESS_RESPONSES.get(createOrder.operationId).status,
        201,
        "the success status matches the frozen 201",
      );
      assert.equal(
        MODEL_SUCCESS_RESPONSES.get(createOrder.operationId).mediaType,
        "application/json",
        "the frozen model declares only the application/json success media type",
      );
      assert.deepEqual(
        modelSuccessOutcome(customer, dualMediaOperation, 201, "text/plain", checkout),
        MODEL_FAIL_CLOSED,
        "only the frozen success-media check rejects the text/plain clone",
      );
    },
  );

  await t.test("malformed checkout bodies fail the actual mount with context", () => {
    assert.equal(
      MODEL_SUCCESS_RESPONSES.get(createOrder.operationId).status,
      201,
      "the malformed bodies are checked under the frozen 201 status",
    );
    assert.equal(
      MODEL_SUCCESS_RESPONSES.get(createOrder.operationId).mediaType,
      "application/json",
      "the malformed bodies are checked under the frozen application/json media type",
    );
    for (const [label, body] of [
      ["missing checkoutUrl", withoutCheckoutUrl],
      ["wrong nested order.revision type", wrongRevision],
      ["missing required order", withoutOrder],
    ]) {
      const context = `mounted checkout ${label}`;
      assert.throws(
        () =>
          assertCommerceSuccessBody(customer, createOrder, 201, "application/json", body, context),
        (error) => error instanceof assert.AssertionError && error.message.includes(context),
        `${label} fails the mounted checkout schema with its context`,
      );
      assert.equal(modelLooksLikeProblem(body), false, `${label} is not a Problem body`);
      assert.deepEqual(
        modelSuccessOutcome(customer, createOrder, 201, "application/json", body),
        MODEL_FAIL_CLOSED,
        `${label} under a declared 201 application/json success is sanitized to 503`,
      );
    }
  });

  await t.test(
    "a Problem body status that differs from the actual status fails only on equality",
    () => {
      const mismatchedStatus = { ...notFound, status: 400 };
      assert.deepEqual(
        modelProblemErrors(mismatchedStatus),
        [],
        "the Problem shape remains valid with only its body status changed",
      );
      assert.equal(
        MODEL_PROBLEM_STATUSES.get("not_found"),
        404,
        "not_found is the global status of the actual 404 response",
      );
      assert.ok(
        MODEL_OPERATION_ERROR_CODES.get("getCommerceOrder")[404].includes("not_found"),
        "getCommerceOrder allows not_found at 404",
      );
      assert.deepEqual(
        modelErrorOutcome("getCommerceOrder", 404, MODEL_PROBLEM_MEDIA_TYPE, mismatchedStatus),
        MODEL_FAIL_CLOSED,
        "only the body-status equality check rejects the mismatched Problem",
      );
      assert.deepEqual(
        modelErrorOutcome("getCommerceOrder", 404, MODEL_PROBLEM_MEDIA_TYPE, notFound),
        { httpStatus: 404, mediaType: MODEL_PROBLEM_MEDIA_TYPE, code: "not_found" },
        "the matching 404 example passes",
      );
    },
  );

  await t.test("error media, shape and code allowlist guards each reject independently", () => {
    assert.deepEqual(
      modelProblemErrors(notFound),
      [],
      "the 404 Problem body is structurally valid",
    );
    assert.deepEqual(
      modelErrorOutcome("getCommerceOrder", 404, "application/json", notFound),
      MODEL_FAIL_CLOSED,
      "plain application/json is not the Problem media type",
    );

    const withoutTitle = { ...notFound };
    delete withoutTitle.title;
    assert.deepEqual(
      modelProblemErrors(withoutTitle),
      ["title"],
      "removing title is the only Problem shape violation",
    );
    assert.equal(withoutTitle.status, 404);
    assert.equal(withoutTitle.code, "not_found");
    assert.deepEqual(
      modelErrorOutcome("getCommerceOrder", 404, MODEL_PROBLEM_MEDIA_TYPE, withoutTitle),
      MODEL_FAIL_CLOSED,
      "the malformed Problem body fails closed before projection",
    );

    const staleRevision = {
      type: "https://api.teck.cloud/problems/stale-revision",
      title: "Revision conflict",
      status: 409,
      code: "stale_revision",
      detail: "The basket revision changed before this request.",
    };
    assert.deepEqual(
      modelErrorOutcome("putCommerceBasket", 409, MODEL_PROBLEM_MEDIA_TYPE, staleRevision),
      { httpStatus: 409, mediaType: MODEL_PROBLEM_MEDIA_TYPE, code: "stale_revision" },
      "the structurally valid stale_revision control passes",
    );
    const excludedTransition = { ...staleRevision, code: "invalid_transition" };
    assert.deepEqual(
      modelProblemErrors(excludedTransition),
      [],
      "the excluded code leaves the Problem body structurally valid",
    );
    assert.equal(excludedTransition.status, 409, "the Problem body status still equals 409");
    assert.equal(
      MODEL_PROBLEM_STATUSES.get("invalid_transition"),
      409,
      "invalid_transition is globally valid at 409",
    );
    assert.equal(
      MODEL_OPERATION_ERROR_CODES.get("putCommerceBasket")[409].includes("invalid_transition"),
      false,
      "putCommerceBasket excludes invalid_transition from its 409 allowlist",
    );
    assert.deepEqual(
      modelErrorOutcome("putCommerceBasket", 409, MODEL_PROBLEM_MEDIA_TYPE, excludedTransition),
      MODEL_FAIL_CLOSED,
      "only the per-operation code allowlist rejects the globally valid invalid_transition",
    );
  });
});

test("success body schema errors distinguish own members, prototypes and extras", () => {
  const syntheticOperation = {
    operationId: "syntheticClosedSuccess",
    responses: {
      200: {
        content: {
          "application/json": {
            schema: {
              type: "object",
              required: ["name"],
              properties: {
                name: { type: "string" },
                rank: { type: "integer" },
              },
              additionalProperties: false,
            },
          },
        },
      },
    },
  };
  const validate = (body) =>
    assertCommerceSuccessBody(
      {},
      syntheticOperation,
      200,
      "application/json",
      body,
      "synthetic closed success",
    );

  assert.doesNotThrow(
    () => validate({ name: "own" }),
    "a required member declared on the value itself passes",
  );
  assert.throws(
    () => validate(Object.create({ name: "inherited" })),
    /\$\.name is required/u,
    "a prototype-only required member is not an own member",
  );
  assert.doesNotThrow(
    () => validate(Object.assign(Object.create({ rank: "inherited" }), { name: "own" })),
    "an inherited declared property is ignored during value traversal",
  );
  assert.throws(
    () => validate({ name: "own", rank: "wrong" }),
    /\$\.rank must be integer/u,
    "the same rank as an own member fails its type check",
  );
  assert.throws(
    () => validate({ name: "own", toString: "benign" }),
    /\$\.toString is not allowed/u,
    "a benign own extra is rejected by the explicitly closed schema",
  );
});

test("checker rejects a per-operation error status removed from the operation responses", () => {
  expectRejected(
    (directory) =>
      mutateOpenApi(directory, "customer.openapi.yaml", ({ paths }) => {
        delete paths["/v1/commerce/basket"].put.responses["422"];
      }),
    "per-operation error allowlist status removal",
    /putCommerceBasket[\s\S]*per-operation error allowlist[\s\S]*missing \["422"\]/u,
  );
});

test("checker rejects a checkout success declared under the wrong status", () => {
  expectRejected(
    (directory) =>
      mutateOpenApi(directory, "customer.openapi.yaml", ({ paths }) => {
        const responses = paths["/v1/commerce/orders"].post.responses;
        responses["200"] = responses["201"];
        delete responses["201"];
      }),
    "checkout success status",
    /createCommerceOrder[\s\S]*frozen success status 201[\s\S]*found 2xx statuses \["200"\]/u,
  );
});

test("checker rejects an extra success media type", () => {
  expectRejected(
    (directory) =>
      mutateOpenApi(directory, "customer.openapi.yaml", ({ paths }) => {
        paths["/v1/commerce/catalog"].get.responses["200"].content["text/plain"] = {
          schema: { type: "string" },
        };
      }),
    "extra success media type",
    /getCommerceCatalog[\s\S]*200 success content[\s\S]*additional media types \["text\/plain"\]/u,
  );
});

test("checker rejects a same-status 409 component that advertises disallowed codes", () => {
  expectRejected(
    (directory) =>
      mutateOpenApi(directory, "customer.openapi.yaml", ({ paths }) => {
        paths["/v1/commerce/basket"].put.responses["409"].$ref = "#/components/responses/Conflict";
      }),
    "same-status 409 component swap",
    /putCommerceBasket[\s\S]*Problem response 409[\s\S]*disallowed \["idempotency_conflict","invalid_transition"\]/u,
  );
});

test("checker rejects a mounted Problem component missing an allowed code", () => {
  expectRejected(
    (directory) =>
      mutateOpenApi(directory, "customer.openapi.yaml", ({ components }) => {
        delete components.responses.Conflict.content["application/problem+json"].examples
          .idempotencyConflict;
      }),
    "missing mounted 409 code",
    /createCommerceOrder[\s\S]*Problem response 409[\s\S]*missing \["idempotency_conflict"\]/u,
  );
});

test("checker rejects a mounted Problem example whose status differs from the response", () => {
  expectRejected(
    (directory) =>
      mutateOpenApi(directory, "customer.openapi.yaml", ({ components }) => {
        components.examples.InvalidRequestProblem.value.status = 404;
      }),
    "mounted Problem status mismatch",
    /customer operation putCommerceBasket[\s\S]*Problem response 400 example invalidRequest status must equal the mounted response status 400; found 404/u,
  );
});

test("checker rejects a mounted Problem example value that is not a Problem object", () => {
  const clean = copyContract();
  try {
    const result = runVerifier(clean.root, clean.internalRoot);
    assert.equal(result.status, 0, `${result.stdout}${result.stderr}`);
  } finally {
    clean.cleanup();
  }
  for (const [label, value] of [
    ["null", null],
    ["array", []],
    ["scalar", "unauthenticated"],
  ]) {
    const contract = copyContract();
    try {
      mutateOpenApi(contract.root, "customer.openapi.yaml", ({ components }) => {
        components.examples.UnauthenticatedProblem.value = value;
      });
      const result = runVerifier(contract.root, contract.internalRoot);
      assert.equal(result.error, undefined, `${label} verifier process starts`);
      assert.equal(result.signal, null, `${label} verifier process is not signalled`);
      assert.equal(result.status, 1, `${label} exits with a contract assertion failure`);
      assert.match(
        result.stderr,
        /customer operation getCommerceCatalog \(GET \/v1\/commerce\/catalog\) Problem response 401 example unauthenticated value must be a Problem object/u,
        `${label} reports the document, operation, status and slot`,
      );
      assert.doesNotMatch(result.stderr, /TypeError/u, `${label} value is not a TypeError`);
    } finally {
      contract.cleanup();
    }
  }
  expectRejected(
    (directory) =>
      mutateOpenApi(directory, "customer.openapi.yaml", ({ components }) => {
        components.examples.UnauthenticatedProblem.value.status = 403;
      }),
    "mounted Problem object with a mismatched status",
    /customer operation getCommerceCatalog[\s\S]*Problem response 401 example unauthenticated status must equal the mounted response status 401; found 403/u,
  );
});

test("checker rejects document-level webhooks", () => {
  expectRejected(
    (directory) =>
      mutateOpenApi(directory, "customer.openapi.yaml", (document) => {
        document.webhooks = {
          orderChanged: {
            post: {
              operationId: "orderChangedWebhook",
              responses: { 200: { description: "Acknowledged" } },
            },
          },
        };
      }),
    "document-level webhooks",
    /customer OpenAPI must not declare webhooks[\s\S]*\["orderChanged"\]/u,
  );
});

test("checker rejects operation callbacks", () => {
  expectRejected(
    (directory) =>
      mutateOpenApi(directory, "admin.openapi.yaml", ({ paths }) => {
        paths["/v1/admin/commerce/tenants/{tenantId}/orders"].get.callbacks = {
          orderChanged: {
            "{$request.query.callbackUrl}": {
              post: { responses: { 200: { description: "Acknowledged" } } },
            },
          },
        };
      }),
    "operation callbacks",
    /listAdminCommerceOrders[\s\S]*must not declare callbacks[\s\S]*\["orderChanged"\]/u,
  );
});

test("checker rejects an unchecked structural OpenAPI change by digest", () => {
  expectRejected(
    (directory) =>
      mutateOpenApi(directory, "customer.openapi.yaml", ({ paths }) => {
        paths["/v1/commerce/catalog"].get.parameters = [
          { name: "locale", in: "query", required: false, schema: { type: "string" } },
        ];
      }),
    "unchecked structural drift",
    /customer\.openapi\.yaml structural digest [0-9a-f]{64} must equal the published v1 contract structure [0-9a-f]{64}; this projection excludes only the approved description prose paths[\s\S]*structural drift/u,
  );
});

test("approved-path structural pins cover every other description", () => {
  for (const [file, digest] of Object.entries(PUBLISHED_STRUCTURE_DIGESTS))
    assert.equal(
      structureDigestOf(contractRoot, file),
      digest,
      `${file} checked-in document projects to the published approved-path structural digest`,
    );
  const contract = copyContract();
  try {
    const baseline = structureDigestOf(contract.root, "customer.openapi.yaml");
    mutateOpenApi(contract.root, "customer.openapi.yaml", (document) => {
      document.info.description = "Approved customer gateway prose may change.";
    });
    assert.equal(
      structureDigestOf(contract.root, "customer.openapi.yaml"),
      baseline,
      "an approved prose edit is excluded from the structural projection",
    );
    mutateOpenApi(contract.root, "customer.openapi.yaml", ({ components }) => {
      components.schemas.Basket.properties.revision.description = "Unapproved prose.";
    });
    assert.notEqual(
      structureDigestOf(contract.root, "customer.openapi.yaml"),
      baseline,
      "a description outside the approved set stays in the structural projection",
    );
  } finally {
    contract.cleanup();
  }
});

test("structure digest preserves own keys that shadow inherited names", () => {
  const canonical =
    '{"__proto__":{"polluted":true},"constructor":"shadow","toString":["text"],"zeta":1}';
  const expected = createHash("sha256").update(canonical).digest("hex");
  const parsed = JSON.parse(canonical);
  assert.equal(
    Object.hasOwn(parsed, "__proto__"),
    true,
    "the parsed fixture keeps __proto__ as an own data property",
  );
  assert.equal(
    commerceStructureDigest(parsed, "admin.openapi.yaml"),
    expected,
    "a parsed own __proto__ member is frozen in the canonical JSON",
  );
  const plain = {};
  Object.defineProperty(plain, "__proto__", {
    value: { polluted: true },
    enumerable: true,
    configurable: true,
    writable: true,
  });
  plain.constructor = "shadow";
  plain.toString = ["text"];
  plain.zeta = 1;
  assert.equal(
    commerceStructureDigest(plain, "admin.openapi.yaml"),
    expected,
    "plain own properties with inherited names hash like the parsed fixture",
  );
  assert.equal({}.polluted, undefined, "the projection never mutates Object.prototype");
});

test("checker accepts edits to approved documentation prose", () => {
  const contract = copyContract();
  try {
    mutateOpenApi(contract.root, "customer.openapi.yaml", (document) => {
      document.info.description = "Updated customer gateway overview.";
      document.components.securitySchemes.bearerAuth.description = "Updated customer bearer prose.";
      document.paths["/v1/commerce/orders"].post.description = "Updated create-order prose.";
      document.paths["/v1/commerce/orders/{orderId}"].get.description = "Updated detail prose.";
      document["x-commerce-error-wire"].description = "Updated error wire prose.";
      document["x-commerce-error-wire"].licensingNotFound.description = "Updated not-found prose.";
      document["x-commerce-error-wire"].licensingConfirmation.description =
        "Updated confirmation prose.";
    });
    mutateOpenApi(contract.root, "admin.openapi.yaml", (document) => {
      document.info.description = "Updated admin gateway overview.";
      document.components.securitySchemes.bearerAuth.description = "Updated admin bearer prose.";
      document.paths[
        "/v1/admin/commerce/tenants/{tenantId}/orders/{orderId}/decision"
      ].post.description = "Updated decision prose.";
      document.paths[
        "/v1/admin/commerce/tenants/{tenantId}/orders/{orderId}/placement-evidence"
      ].post.description = "Updated placement evidence prose.";
    });
    const result = runVerifier(contract.root, contract.internalRoot);
    assert.equal(result.status, 0, `${result.stdout}${result.stderr}`);
  } finally {
    contract.cleanup();
  }
});

test("checker rejects a description added to a frozen schema property", () => {
  expectRejected(
    (directory) =>
      mutateOpenApi(directory, "customer.openapi.yaml", ({ components }) => {
        components.schemas.Basket.properties.revision.description = "Unapproved prose.";
      }),
    "non-approved schema property description",
    /customer\.openapi\.yaml non-approved description \/components\/schemas\/Basket\/properties\/revision\/description is structural and may not be added/u,
  );
});

test("checker rejects a description added inside a mounted example value", () => {
  expectRejected(
    (directory) => {
      mutateJson(directory, "example-basket-empty.json", ({ response }) => {
        response.description = "Unapproved example prose.";
      });
      mutateOpenApi(directory, "customer.openapi.yaml", ({ components }) => {
        components.examples.EmptyBasket.value.description = "Unapproved example prose.";
      });
    },
    "non-approved example description",
    /customer\.openapi\.yaml non-approved description \/components\/examples\/EmptyBasket\/value\/description is structural and may not be added/u,
  );
});

test("checker rejects an edit to a frozen non-approved description", () => {
  expectRejected(
    (directory) =>
      mutateOpenApi(directory, "customer.openapi.yaml", ({ components }) => {
        components.responses.NotFound.description = "Edited frozen response prose.";
      }),
    "non-approved response description",
    /customer\.openapi\.yaml non-approved description \/components\/responses\/NotFound\/description is structural and must not change/u,
  );
});

test("verifier CLI validates without arguments and rejects every argument with usage", () => {
  const cleanEnv = { ...process.env };
  delete cleanEnv.TECK_COMMERCE_CONTRACT_ROOT;
  delete cleanEnv.TECK_COMMERCE_INTERNAL_V2_ROOT;
  const untouched = spawnSync(process.execPath, [verifier], {
    encoding: "utf8",
    cwd: repoRoot,
    env: cleanEnv,
    timeout: 120_000,
  });
  assert.equal(untouched.status, 0, `${untouched.stdout}${untouched.stderr}`);
  assert.equal(
    untouched.stdout,
    "Validated 10 operations, 10 edge routes, 2 service documents, 6 transport profiles, 36 fixtures, 2 event schemas, 38 protobuf messages and the license verification matrix.\n",
  );
  assert.equal(untouched.stderr, "");

  const pins = path.join(os.tmpdir(), "anything.json");
  for (const args of [
    ["--structure-pins", pins],
    ["--structure-pins", pins, "--any-other-argument"],
    ["--any-other-argument"],
  ]) {
    const result = spawnSync(process.execPath, [verifier, ...args], {
      encoding: "utf8",
      cwd: repoRoot,
      env: {
        ...cleanEnv,
        TECK_COMMERCE_CONTRACT_ROOT: path.join(os.tmpdir(), "teck-missing-contract"),
        TECK_COMMERCE_INTERNAL_V2_ROOT: path.join(os.tmpdir(), "teck-missing-internal"),
      },
      timeout: 120_000,
    });
    assert.equal(result.status, 1, `${args.join(" ")} exits with a usage error`);
    assert.equal(result.stdout, "", `${args.join(" ")} validates nothing`);
    assert.equal(
      result.stderr,
      "Usage: node tools/verify-commerce-contract.mjs (no arguments accepted)\n",
    );
  }
});

test("imported verifier accepts a structural variant with explicit fixture digests", () => {
  const contract = copyContract();
  try {
    mutateOpenApi(contract.root, "customer.openapi.yaml", ({ paths }) => {
      paths["/v1/commerce/catalog"].get.parameters = [
        { name: "locale", in: "query", required: false, schema: { type: "string" } },
      ];
    });
    const variant = verifyCommerceContract({
      root: contract.root,
      internalRoot: contract.internalRoot,
      structureDigests: structureDigestsForFixture(contract.root),
    });
    assert.equal(variant.fixtures, 36);
    assert.equal(variant.licenseMatrix, true);
    assert.equal(variant.operations, 10);
    assert.throws(
      () =>
        verifyCommerceContract({
          root: contract.root,
          internalRoot: contract.internalRoot,
          structureDigests: new Map(Object.entries(PUBLISHED_STRUCTURE_DIGESTS)),
        }),
      /customer\.openapi\.yaml structural digest [0-9a-f]{64} must equal the published v1 contract structure [0-9a-f]{64}; this projection excludes only the approved description prose paths[\s\S]*structural drift/u,
    );
  } finally {
    contract.cleanup();
  }
});

test("imported verifier keeps the description surface check with fixture digests", () => {
  const contract = copyContract();
  try {
    mutateOpenApi(contract.root, "customer.openapi.yaml", ({ components }) => {
      components.responses.NotFound.description = "Edited despite fixture digests.";
    });
    assert.throws(
      () =>
        verifyCommerceContract({
          root: contract.root,
          internalRoot: contract.internalRoot,
          structureDigests: structureDigestsForFixture(contract.root),
        }),
      /customer\.openapi\.yaml non-approved description \/components\/responses\/NotFound\/description is structural and must not change/u,
    );
  } finally {
    contract.cleanup();
  }
});

test("imported verifier keeps per-call structure digests across repeated calls", () => {
  const contract = copyContract();
  let clean;
  try {
    clean = verifyCommerceContract({
      root: contract.root,
      internalRoot: contract.internalRoot,
    });
    assert.equal(clean.fixtures, 36);
    assert.equal(clean.licenseMatrix, true);
    mutateOpenApi(contract.root, "customer.openapi.yaml", ({ paths }) => {
      paths["/v1/commerce/catalog"].get.parameters = [
        { name: "locale", in: "query", required: false, schema: { type: "string" } },
      ];
    });
    const variant = verifyCommerceContract({
      root: contract.root,
      internalRoot: contract.internalRoot,
      structureDigests: structureDigestsForFixture(contract.root),
    });
    assert.equal(variant.fixtures, 36);
    assert.throws(
      () =>
        verifyCommerceContract({
          root: contract.root,
          internalRoot: contract.internalRoot,
        }),
      /customer\.openapi\.yaml structural digest [0-9a-f]{64} must equal the published v1 contract structure/u,
      "a later default-pin call is not affected by the earlier variant call",
    );
  } finally {
    contract.cleanup();
  }
  const independent = copyContract();
  try {
    assert.deepEqual(
      verifyCommerceContract({
        root: independent.root,
        internalRoot: independent.internalRoot,
      }),
      clean,
      "an independent clean fixture root reproduces the original summary",
    );
  } finally {
    independent.cleanup();
  }
});

test("importing the verifier validates nothing", () => {
  const missing = path.join(os.tmpdir(), "teck-commerce-import-missing");
  const result = spawnSync(
    process.execPath,
    [
      "--input-type=module",
      "-e",
      `import ${JSON.stringify(pathToFileURL(verifier).href)}; console.log("imported")`,
    ],
    {
      encoding: "utf8",
      cwd: repoRoot,
      env: {
        ...process.env,
        TECK_COMMERCE_CONTRACT_ROOT: path.join(missing, "contract"),
        TECK_COMMERCE_INTERNAL_V2_ROOT: path.join(missing, "internal"),
      },
      timeout: 120_000,
    },
  );
  assert.equal(result.status, 0, `${result.stdout}${result.stderr}`);
  assert.equal(result.stdout, "imported\n");
  assert.equal(result.stderr, "");
});

test("checker rejects an external OpenAPI schema reference", () => {
  expectRejected(
    (directory) =>
      mutateOpenApi(directory, "customer.openapi.yaml", ({ paths }) => {
        paths["/v1/commerce/catalog"].get.responses["200"].content["application/json"].schema = {
          $ref: "https://example.test/catalog.schema.json",
        };
      }),
    "external schema reference",
    /reference "https:\/\/example\.test\/catalog\.schema\.json" must resolve inside the validated document[\s\S]*outside the validated boundary/u,
  );
});

test("checker rejects an unresolved dynamic schema reference", () => {
  expectRejected(
    (directory) =>
      mutateOpenApi(directory, "customer.openapi.yaml", ({ components }) => {
        components.schemas.CatalogResponse.properties.offers.items.$dynamicRef = "#missingAnchor";
      }),
    "unresolved dynamic reference",
    /reference "#missingAnchor" has no \$anchor or \$dynamicAnchor named missingAnchor inside the validated document/u,
  );
});

test("checker rejects an embedded schema base URI", () => {
  expectRejected(
    (directory) =>
      mutateOpenApi(directory, "customer.openapi.yaml", ({ components }) => {
        components.schemas.CatalogResponse.$id = "https://example.test/catalog.schema.json";
      }),
    "embedded schema base URI",
    /components\/schemas\/CatalogResponse\/\$id declares \$id, which changes the base URI/u,
  );
});

test("checker rejects a Path Item reference in a frozen public document", () => {
  expectRejected(
    (directory) =>
      mutateOpenApi(directory, "customer.openapi.yaml", (document) => {
        document.components.pathItems = {
          Unused: {
            get: {
              operationId: "unusedCommerceOperation",
              responses: { 200: { description: "Unused" } },
            },
          },
        };
        document.paths["/v1/commerce/catalog"] = { $ref: "#/components/pathItems/Unused" };
      }),
    "Path Item reference",
    /Path Item references are not allowed in the frozen public documents/u,
  );
});

test("checker rejects a path-level server declaration equal to the frozen origin", () => {
  expectRejected(
    (directory) =>
      mutateOpenApi(directory, "customer.openapi.yaml", ({ paths }) => {
        paths["/v1/commerce/catalog"].servers = [{ url: "https://api.teck.cloud" }];
      }),
    "path-level server freeze",
    /customer path \/v1\/commerce\/catalog must not declare path-level servers[\s\S]*frozen out/u,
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

test("checker rejects a path-level server origin override", () => {
  expectRejected(
    (directory) =>
      mutateOpenApi(directory, "customer.openapi.yaml", ({ paths }) => {
        paths["/v1/commerce/catalog"].servers = [{ url: "http://api.teck.cloud" }];
      }),
    "path-level server origin override",
    /customer operation getCommerceCatalog \(GET \/v1\/commerce\/catalog\) effective servers must be exactly \[\{"url":"https:\/\/api\.teck\.cloud"\}\][\s\S]*path \[\{"url":"http:\/\/api\.teck\.cloud"\}\][\s\S]*resolve to \[\{"url":"http:\/\/api\.teck\.cloud"\}\]/u,
  );
});

test("checker rejects an operation-level server origin override", () => {
  expectRejected(
    (directory) =>
      mutateOpenApi(directory, "customer.openapi.yaml", ({ paths }) => {
        paths["/v1/commerce/catalog"].get.servers = [{ url: "https://evil.example" }];
      }),
    "operation-level server origin override",
    /customer operation getCommerceCatalog \(GET \/v1\/commerce\/catalog\) effective servers must be exactly \[\{"url":"https:\/\/api\.teck\.cloud"\}\][\s\S]*operation \[\{"url":"https:\/\/evil\.example"\}\][\s\S]*resolve to \[\{"url":"https:\/\/evil\.example"\}\]/u,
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

test("Orders uses the centrally pinned FastEndpoints generator for its build and CLI", () => {
  const host = path.join(repoRoot, "src/services/commerce/orders/Orders.Host");
  const project = fs.readFileSync(path.join(host, "Orders.Host.csproj"), "utf8");
  const manifest = JSON.parse(fs.readFileSync(path.join(host, "dotnet-tools.json"), "utf8"));
  const version = pinnedPackageVersion("FastEndpoints.Generator");
  assert.equal(project.match(/<GeneratorCliVersion>([^<]+)<\/GeneratorCliVersion>/u)?.[1], version);
  assert.equal(manifest.tools["fastendpoints.generator.cli"].version, version);
});

// Resolve the Google.Protobuf assembly the producer actually restored. The
// locked producer build writes obj/project.assets.json next to the harness
// project; its packageFolders and net10.0 target decide the package location
// and asset, so a configured package folder or another compatible TFM is
// honoured without guessing the NuGet cache and without restoring or
// rebuilding the producer.
const COMPATIBLE_PROTOBUF_ASSETS = [
  /^lib\/net10\.0\//u,
  /^lib\/net9\.0\//u,
  /^lib\/net8\.0\//u,
  /^lib\/net7\.0\//u,
  /^lib\/net6\.0\//u,
  /^lib\/net5\.0\//u,
  /^lib\/netcoreapp3\.1\//u,
  /^lib\/netstandard2\.1\//u,
  /^lib\/netstandard2\.0\//u,
];

function googleProtobufAssembly(projectPath) {
  const protobufVersion = pinnedPackageVersion("Google.Protobuf");
  const assetsFile = path.join(path.dirname(projectPath), "obj", "project.assets.json");
  assert.ok(
    fs.existsSync(assetsFile),
    `Google.Protobuf ${protobufVersion} must be resolved from the producer's ${assetsFile}; run the locked producer build first so its restore records the package folder and asset, and never restore or rebuild the producer to inspect descriptors`,
  );
  const assets = JSON.parse(fs.readFileSync(assetsFile, "utf8"));
  const packageKey = `Google.Protobuf/${protobufVersion}`;
  const assetPaths = new Set();
  for (const [targetName, target] of Object.entries(assets.targets ?? {})) {
    if (targetName !== "net10.0" && !targetName.startsWith("net10.0/")) continue;
    const entry = Object.entries(target ?? {}).find(
      ([key]) => key.toLowerCase() === packageKey.toLowerCase(),
    )?.[1];
    if (!entry) continue;
    for (const asset of [...Object.keys(entry.compile ?? {}), ...Object.keys(entry.runtime ?? {})])
      if (asset.endsWith(".dll")) assetPaths.add(asset);
  }
  assert.ok(
    assetPaths.size > 0,
    `${assetsFile} must record a net10.0 compile or runtime asset for Google.Protobuf ${protobufVersion}; found targets ${JSON.stringify(Object.keys(assets.targets ?? {}))}`,
  );
  const preferred = [...assetPaths]
    .map((asset) => ({
      asset,
      rank: COMPATIBLE_PROTOBUF_ASSETS.findIndex((pattern) =>
        pattern.test(asset.replaceAll("\\", "/")),
      ),
    }))
    .filter(({ rank }) => rank >= 0)
    .sort((left, right) => left.rank - right.rank);
  assert.ok(
    preferred.length > 0,
    `${assetsFile} must record a net10.0-compatible asset for Google.Protobuf ${protobufVersion}; found ${JSON.stringify([...assetPaths])}`,
  );
  const packageFolders = Object.keys(assets.packageFolders ?? {});
  assert.ok(
    packageFolders.length > 0,
    `${assetsFile} must declare at least one package folder for Google.Protobuf ${protobufVersion}`,
  );
  const candidates = packageFolders.flatMap((folder) =>
    preferred.map(({ asset }) => path.resolve(folder, "google.protobuf", protobufVersion, asset)),
  );
  const assembly = candidates.find((candidate) => fs.existsSync(candidate));
  assert.ok(
    assembly,
    `Google.Protobuf ${protobufVersion} must resolve to an existing assembly from the package folders in ${assetsFile}; tried ${JSON.stringify(candidates)}; the descriptor reader references the restored asset directly and never restores or rebuilds packages`,
  );
  return assembly;
}

function xmlText(value) {
  return value
    .replaceAll("&", "&amp;")
    .replaceAll("<", "&lt;")
    .replaceAll(">", "&gt;")
    .replaceAll('"', "&quot;");
}

// The reader references the exact producer assembly and the restored
// Google.Protobuf assembly directly. A ProjectReference or PackageReference
// would let the reader build restore or rebuild the producer, so the reader
// carries neither and its restore needs no packages.
function writeDescriptorReader(parent, harnessAssembly, protobufAssembly) {
  const readerDirectory = path.join(parent, "descriptor-reader");
  fs.mkdirSync(readerDirectory, { recursive: true });
  // The reader is independent of the producer harness: its own global.json
  // selects the pinned SDK, and an empty Directory.Build.props stops the
  // inherited-search above the scratch tree so repository analyzers and
  // package references never enter this package-free build.
  const globalJson = path.join(repoRoot, "global.json");
  fs.copyFileSync(globalJson, path.join(readerDirectory, "global.json"));
  assert.deepEqual(
    fs.readFileSync(path.join(readerDirectory, "global.json")),
    fs.readFileSync(globalJson),
    "the descriptor reader copies the repository global.json byte-for-byte",
  );
  fs.writeFileSync(path.join(readerDirectory, "Directory.Build.props"), "<Project />\n");
  const harnessPath = path.resolve(harnessAssembly);
  const protobufPath = path.resolve(protobufAssembly);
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
    <Reference Include="Commerce.Contract.Protos">
      <HintPath>${xmlText(harnessPath)}</HintPath>
      <Private>false</Private>
    </Reference>
    <Reference Include="Google.Protobuf">
      <HintPath>${xmlText(protobufPath)}</HintPath>
    </Reference>
  </ItemGroup>
</Project>
`,
  );
  fs.writeFileSync(path.join(readerDirectory, "Program.cs"), DESCRIPTOR_READER_SOURCE);
  const generated = fs.readFileSync(path.join(readerDirectory, "reader.csproj"), "utf8");
  assert.doesNotMatch(
    generated,
    /<(?:ProjectReference|PackageReference)\b/u,
    "the descriptor reader must reference assemblies directly, never the producer project or a package",
  );
  assert.match(
    generated,
    /<Reference Include="Commerce\.Contract\.Protos">[\s\S]*<HintPath>[^<]*Commerce\.Contract\.Protos\.dll<\/HintPath>[\s\S]*<Private>false<\/Private>/u,
    "the descriptor reader references the exact producer assembly and never copies it",
  );
  return readerDirectory;
}

function buildProtobufContract(projectPath, { rebuild = true } = {}) {
  const version = spawnSync("dotnet", ["--version"], {
    cwd: path.dirname(projectPath),
    encoding: "utf8",
    timeout: 60_000,
  });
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
    [
      "build",
      projectPath,
      "-p:RestoreLockedMode=true",
      ...(rebuild ? ["-t:Rebuild"] : []),
      "-nologo",
      "-v",
      "minimal",
    ],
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

// Frozen reference for the retained v1 wire. Transcribed from the published v1
// contract at commit 32e6421d7595582600ceaa9411bc26454ee966d3; the published
// proto blobs are 404c5b912e549fe9364782113da1039222fa998f (orders.proto) and
// 3de6dedcf81f2731082df12a4e96d50441908dab (licensing.proto), both identical
// to the working-tree files. Each field records the compiled descriptor shape
// after normalizing the declaring package out of typeName, so the retained v1
// baseline and the v2 cutover are compared against the same immutable
// expectation rather than against descriptors compiled from mutable inputs.
const PINNED_V1_DESCRIPTOR_REFERENCE = {
  orders: {
    messages: {
      CheckCurrentEntitlementRequest: [
        {
          name: "tenant_id",
          number: 1,
          type: "String",
          typeName: null,
          repeated: false,
          optional: false,
          presence: false,
        },
        {
          name: "order_id",
          number: 2,
          type: "String",
          typeName: null,
          repeated: false,
          optional: false,
          presence: false,
        },
        {
          name: "subscription_id",
          number: 3,
          type: "String",
          typeName: null,
          repeated: false,
          optional: false,
          presence: false,
        },
        {
          name: "desired_revision",
          number: 4,
          type: "UInt32",
          typeName: null,
          repeated: false,
          optional: false,
          presence: false,
        },
      ],
      CheckCurrentEntitlementResponse: [
        {
          name: "eligible",
          number: 1,
          type: "Bool",
          typeName: null,
          repeated: false,
          optional: false,
          presence: false,
        },
      ],
    },
    enums: {},
  },
  licensing: {
    messages: {
      LicenseEnvelope: [
        {
          name: "document",
          number: 1,
          type: "String",
          typeName: null,
          repeated: false,
          optional: false,
          presence: false,
        },
        {
          name: "key_id",
          number: 2,
          type: "String",
          typeName: null,
          repeated: false,
          optional: false,
          presence: false,
        },
        {
          name: "revision",
          number: 3,
          type: "UInt32",
          typeName: null,
          repeated: false,
          optional: false,
          presence: false,
        },
        {
          name: "expires_at",
          number: 4,
          type: "Message",
          typeName: ".google.protobuf.Timestamp",
          repeated: false,
          optional: false,
          presence: true,
        },
      ],
      GetCurrentLicenseRequest: [
        {
          name: "tenant_id",
          number: 1,
          type: "String",
          typeName: null,
          repeated: false,
          optional: false,
          presence: false,
        },
        {
          name: "order_id",
          number: 2,
          type: "String",
          typeName: null,
          repeated: false,
          optional: false,
          presence: false,
        },
        {
          name: "subscription_id",
          number: 3,
          type: "String",
          typeName: null,
          repeated: false,
          optional: false,
          presence: false,
        },
        {
          name: "desired_revision",
          number: 4,
          type: "UInt32",
          typeName: null,
          repeated: false,
          optional: false,
          presence: false,
        },
      ],
      GetCurrentLicenseResponse: [
        {
          name: "license",
          number: 1,
          type: "Message",
          typeName: "LicenseEnvelope",
          repeated: false,
          optional: false,
          presence: true,
        },
      ],
      VerifyLicenseRequest: [
        {
          name: "document",
          number: 1,
          type: "String",
          typeName: null,
          repeated: false,
          optional: false,
          presence: false,
        },
        {
          name: "expected_tenant_id",
          number: 2,
          type: "String",
          typeName: null,
          repeated: false,
          optional: false,
          presence: false,
        },
        {
          name: "expected_subscription_id",
          number: 3,
          type: "String",
          typeName: null,
          repeated: false,
          optional: false,
          presence: false,
        },
      ],
      VerifyLicenseResponse: [
        {
          name: "valid",
          number: 1,
          type: "Bool",
          typeName: null,
          repeated: false,
          optional: false,
          presence: false,
        },
        {
          name: "claims",
          number: 2,
          type: "Message",
          typeName: "LicenseClaims",
          repeated: false,
          optional: false,
          presence: true,
        },
        {
          name: "rejection",
          number: 3,
          type: "Enum",
          typeName: "RejectionCode",
          repeated: false,
          optional: false,
          presence: false,
        },
      ],
      LicenseClaims: [
        {
          name: "tenant_id",
          number: 1,
          type: "String",
          typeName: null,
          repeated: false,
          optional: false,
          presence: false,
        },
        {
          name: "order_id",
          number: 2,
          type: "String",
          typeName: null,
          repeated: false,
          optional: false,
          presence: false,
        },
        {
          name: "subscription_id",
          number: 3,
          type: "String",
          typeName: null,
          repeated: false,
          optional: false,
          presence: false,
        },
        {
          name: "tier",
          number: 4,
          type: "Enum",
          typeName: "Tier",
          repeated: false,
          optional: false,
          presence: false,
        },
        {
          name: "add_on_codes",
          number: 5,
          type: "String",
          typeName: null,
          repeated: true,
          optional: false,
          presence: false,
        },
        {
          name: "revision",
          number: 6,
          type: "UInt32",
          typeName: null,
          repeated: false,
          optional: false,
          presence: false,
        },
        {
          name: "key_id",
          number: 7,
          type: "String",
          typeName: null,
          repeated: false,
          optional: false,
          presence: false,
        },
        {
          name: "expires_at",
          number: 8,
          type: "Message",
          typeName: ".google.protobuf.Timestamp",
          repeated: false,
          optional: false,
          presence: true,
        },
      ],
    },
    enums: {
      Tier: [
        { name: "TIER_UNSPECIFIED", number: 0 },
        { name: "TIER_SHARED", number: 1 },
        { name: "TIER_DEDICATED", number: 2 },
      ],
      RejectionCode: [
        { name: "REJECTION_CODE_UNSPECIFIED", number: 0 },
        { name: "REJECTION_CODE_INVALID_SIGNATURE", number: 1 },
        { name: "REJECTION_CODE_EXPIRED", number: 2 },
        { name: "REJECTION_CODE_REVOKED", number: 3 },
        { name: "REJECTION_CODE_WRONG_BINDING", number: 4 },
        { name: "REJECTION_CODE_UNKNOWN_KEY", number: 5 },
      ],
    },
  },
};

function assertPinnedDescriptorReference(file, reference) {
  for (const [messageName, fields] of Object.entries(reference.messages)) {
    const message = file.messages.find((candidate) => candidate.name === messageName);
    assert.ok(
      message,
      `compiled ${file.package} must declare the retained message ${messageName} from the published v1 contract at commit 32e6421d7595582600ceaa9411bc26454ee966d3`,
    );
    const observed = message.fields.map((field) => normalizeDescriptorField(field, file.package));
    assert.deepEqual(
      observed,
      fields,
      `compiled ${file.package} ${messageName} must match the retained field shape of the published v1 contract at commit 32e6421d7595582600ceaa9411bc26454ee966d3; expected ${JSON.stringify(fields)}; found ${JSON.stringify(observed)}`,
    );
  }
  for (const [enumName, values] of Object.entries(reference.enums)) {
    const descriptor = file.enums.find((candidate) => candidate.name === enumName);
    assert.ok(
      descriptor,
      `compiled ${file.package} must declare the retained enum ${enumName} from the published v1 contract at commit 32e6421d7595582600ceaa9411bc26454ee966d3`,
    );
    assert.deepEqual(
      descriptor.values,
      values,
      `compiled ${file.package} ${enumName} must match the retained enum values of the published v1 contract at commit 32e6421d7595582600ceaa9411bc26454ee966d3; expected ${JSON.stringify(values)}; found ${JSON.stringify(descriptor.values)}`,
    );
  }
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
  // Anchor both compiled generations to the published v1 baseline. The v1
  // check fails loudly when its source drifts; the v2 check proves the cutover
  // preserves the retained wire without trusting the mutable v1 compilation.
  assertPinnedDescriptorReference(ordersV1, PINNED_V1_DESCRIPTOR_REFERENCE.orders);
  assertPinnedDescriptorReference(licensingV1, PINNED_V1_DESCRIPTOR_REFERENCE.licensing);
  assertPinnedDescriptorReference(ordersV2, PINNED_V1_DESCRIPTOR_REFERENCE.orders);
  assertPinnedDescriptorReference(licensingV2, PINNED_V1_DESCRIPTOR_REFERENCE.licensing);
}

function writeTemporaryHarness() {
  const parent = fs.mkdtempSync(path.join(os.tmpdir(), "teck-commerce-descriptor-harness-"));
  try {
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
    fs.copyFileSync(
      path.join(contractRoot, "Commerce.Contract.Protos.csproj"),
      path.join(contract, "Commerce.Contract.Protos.csproj"),
    );
    return {
      parent,
      contract,
      project: path.join(contract, "Commerce.Contract.Protos.csproj"),
    };
  } catch (error) {
    fs.rmSync(parent, { recursive: true, force: true });
    throw error;
  }
}

function writeIncompleteLicensingV2Harness() {
  const harness = writeTemporaryHarness();
  try {
    const project = fs.readFileSync(harness.project, "utf8");
    const withoutLicensing = project.replace(
      '    <Protobuf Include="../internal/v2/licensing.proto" GrpcServices="None"\n              OutputDir="$(IntermediateOutputPath)internal-v2" />\n',
      "",
    );
    assert.notEqual(
      withoutLicensing,
      project,
      "the incomplete harness must omit the licensing v2 proto from the compiled project",
    );
    fs.writeFileSync(harness.project, withoutLicensing);
    return harness;
  } catch (error) {
    fs.rmSync(harness.parent, { recursive: true, force: true });
    throw error;
  }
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

function sha256File(file) {
  return createHash("sha256").update(fs.readFileSync(file)).digest("hex");
}

test("protobuf contract compiles with locked restore and exposes the frozen v2 descriptors", () => {
  // Exactly one producer build: the locked, rebuilt harness. The descriptor
  // reader lives in the same scratch parent and only reads the assembly it
  // produced; nothing is written under the repository contract directory.
  const harness = writeTemporaryHarness();
  try {
    buildProtobufContract(harness.project);
    const harnessAssembly = compiledHarnessAssembly(harness.project);
    assert.ok(
      fs.existsSync(harnessAssembly),
      `the single locked producer build must emit the harness assembly at ${harnessAssembly}`,
    );
    const digest = sha256File(harnessAssembly);
    const { mtimeMs } = fs.statSync(harnessAssembly);
    const readerDirectory = writeDescriptorReader(
      harness.parent,
      harnessAssembly,
      googleProtobufAssembly(harness.project),
    );
    const report = readCompiledDescriptors(readerDirectory, harnessAssembly);
    assert.equal(
      sha256File(harnessAssembly),
      digest,
      "building and running the descriptor reader must leave the producer assembly byte-identical",
    );
    assert.equal(
      fs.statSync(harnessAssembly).mtimeMs,
      mtimeMs,
      "building and running the descriptor reader must not rewrite or touch the producer assembly",
    );
    assertCompiledV2Contract(report);
  } finally {
    fs.rmSync(harness.parent, { recursive: true, force: true });
  }
});

test("checker rejects a fresh build that omits the licensing v2 descriptor", () => {
  const incomplete = writeIncompleteLicensingV2Harness();
  let temporary;
  try {
    temporary = fs.mkdtempSync(path.join(os.tmpdir(), "teck-commerce-descriptor-negative-"));
    buildProtobufContract(incomplete.project, { rebuild: false });
    const harnessAssembly = compiledHarnessAssembly(incomplete.project);
    const readerDirectory = writeDescriptorReader(
      temporary,
      harnessAssembly,
      googleProtobufAssembly(incomplete.project),
    );
    const report = readCompiledDescriptors(readerDirectory, harnessAssembly);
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
    if (temporary) fs.rmSync(temporary, { recursive: true, force: true });
    fs.rmSync(incomplete.parent, { recursive: true, force: true });
  }
});

test("checker rejects a compiled v1 field that drifts from the pinned baseline", () => {
  const harness = writeTemporaryHarness();
  let temporary;
  try {
    const ordersProto = path.join(harness.contract, "orders.proto");
    const source = fs.readFileSync(ordersProto, "utf8");
    const anchor = "message CheckCurrentEntitlementRequest {\n  string tenant_id = 1;";
    assert.ok(
      source.includes(anchor),
      "the retained v1 field-baseline mutation anchor exists in orders.proto",
    );
    fs.writeFileSync(
      ordersProto,
      source.replace(anchor, "message CheckCurrentEntitlementRequest {\n  bytes tenant_id = 1;"),
    );
    temporary = fs.mkdtempSync(
      path.join(os.tmpdir(), "teck-commerce-descriptor-baseline-negative-"),
    );
    // One locked producer build of the mutated temp harness. The descriptor
    // reader only reads the assembly it produced.
    buildProtobufContract(harness.project);
    const harnessAssembly = compiledHarnessAssembly(harness.project);
    assert.ok(
      fs.existsSync(harnessAssembly),
      `the locked producer build must emit the mutated harness assembly at ${harnessAssembly}`,
    );
    const readerDirectory = writeDescriptorReader(
      temporary,
      harnessAssembly,
      googleProtobufAssembly(harness.project),
    );
    const report = readCompiledDescriptors(readerDirectory, harnessAssembly);
    let failure;
    try {
      assertCompiledV2Contract(report);
    } catch (error) {
      failure = error;
    }
    assert.ok(
      failure,
      "a mutated retained v1 field must fail at the compiled pinned-v1 descriptor assertion",
    );
    assert.match(
      failure.message,
      /teck\.cloud\.commerce\.orders\.v1/u,
      "the descriptor diagnostic names the v1 Orders package",
    );
    assert.match(
      failure.message,
      /CheckCurrentEntitlementRequest/u,
      "the descriptor diagnostic names the retained v1 message",
    );
    assert.match(
      failure.message,
      /tenant_id/u,
      "the descriptor diagnostic names the mutated v1 field",
    );
    assert.match(
      failure.message,
      /published v1 contract/u,
      "the descriptor diagnostic names the pinned published v1 baseline",
    );
    assert.doesNotMatch(
      failure.message,
      /missing its descriptor|must exist after dotnet build|ENOENT|no such file/iu,
      "the field-baseline failure is not a descriptor-omission or generated-file check",
    );
  } finally {
    if (temporary) fs.rmSync(temporary, { recursive: true, force: true });
    fs.rmSync(harness.parent, { recursive: true, force: true });
  }
});
