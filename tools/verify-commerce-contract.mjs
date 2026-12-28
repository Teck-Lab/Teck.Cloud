// Commerce contract verifier.
//
// Usage: node tools/verify-commerce-contract.mjs
//
// The CLI validates the published contract at the repository default root (or
// the root selected by TECK_COMMERCE_CONTRACT_ROOT) and rejects every argument.
// Importing this module only defines `verifyCommerceContract`; it reads no
// contract file and runs no assertion until the function is called.
import assert from "node:assert/strict";
import { createHash } from "node:crypto";
import fs from "node:fs";
import path from "node:path";
import { fileURLToPath } from "node:url";
import { parse } from "yaml";

const UUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/;
const PROBLEM_CODES = new Map([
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
const ORDER_STATUSES = [
  "pendingPayment",
  "pendingApproval",
  "pendingReadiness",
  "active",
  "rejected",
  "failed",
];
const SAFE_INTEGER = 9007199254740991;
const MAX_UINT32 = 4294967295;

// Frozen effective public origin. Every public operation resolves its servers
// through operation -> path -> document inheritance; each effective value is
// pinned to this single HTTPS origin with no variables and no second entry.
const FROZEN_PUBLIC_SERVERS = [{ url: "https://api.teck.cloud" }];

// Frozen public v1 wire. This hardcoded inventory is the authority for the ten
// public operations; the verifier must never derive the expected surface from
// the OpenAPI documents or the edge topology it is validating. Each entry also
// freezes the exact response status set so a status cannot be silently added or
// removed while every example mount still resolves.
const FROZEN_PUBLIC_OPERATIONS = [
  ["customer", "GET", "/v1/commerce/catalog", "getCommerceCatalog", ["200", "401", "403", "503"]],
  ["customer", "GET", "/v1/commerce/basket", "getCommerceBasket", ["200", "401", "403", "503"]],
  [
    "customer",
    "PUT",
    "/v1/commerce/basket",
    "putCommerceBasket",
    ["200", "400", "401", "403", "409", "422", "503"],
  ],
  [
    "customer",
    "GET",
    "/v1/commerce/orders",
    "listCommerceOrders",
    ["200", "400", "401", "403", "404", "503"],
  ],
  [
    "customer",
    "POST",
    "/v1/commerce/orders",
    "createCommerceOrder",
    ["201", "400", "401", "403", "404", "409", "503"],
  ],
  [
    "customer",
    "GET",
    "/v1/commerce/orders/{orderId}",
    "getCommerceOrder",
    ["200", "400", "401", "403", "404", "503"],
  ],
  [
    "admin",
    "GET",
    "/v1/admin/commerce/tenants/{tenantId}/orders",
    "listAdminCommerceOrders",
    ["200", "400", "401", "403", "404", "503"],
  ],
  [
    "admin",
    "GET",
    "/v1/admin/commerce/tenants/{tenantId}/orders/{orderId}",
    "getAdminCommerceOrder",
    ["200", "400", "401", "403", "404", "503"],
  ],
  [
    "admin",
    "POST",
    "/v1/admin/commerce/tenants/{tenantId}/orders/{orderId}/decision",
    "decideAdminCommerceOrder",
    ["200", "400", "401", "403", "404", "409", "503"],
  ],
  [
    "admin",
    "POST",
    "/v1/admin/commerce/tenants/{tenantId}/orders/{orderId}/placement-evidence",
    "recordAdminPlacementEvidence",
    ["200", "400", "401", "403", "404", "409", "503"],
  ],
];
const frozenOperationKey = (operation) => operation.slice(0, 4).join(" ");
const FROZEN_OPERATION_KEYS = new Set(FROZEN_PUBLIC_OPERATIONS.map(frozenOperationKey));
const FROZEN_RESPONSE_STATUSES = new Map(
  FROZEN_PUBLIC_OPERATIONS.map((operation) => [frozenOperationKey(operation), operation[4]]),
);

// Validate the producer contract independently of the OpenAPI documents.
// A globally valid error can still be wrong for a particular operation.
// YARP forwards service responses without interpreting this table.
const FROZEN_OPERATION_ERROR_CODES = new Map([
  [
    "getCommerceCatalog",
    {
      401: ["unauthenticated"],
      403: ["forbidden"],
      503: ["dependency_unavailable"],
    },
  ],
  [
    "getCommerceBasket",
    {
      401: ["unauthenticated"],
      403: ["forbidden"],
      503: ["dependency_unavailable"],
    },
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
const FROZEN_OPERATION_409_CODES = {
  createCommerceOrder: ["idempotency_conflict", "invalid_transition", "stale_revision"],
  decideAdminCommerceOrder: ["invalid_transition", "stale_revision"],
  putCommerceBasket: ["stale_revision"],
  recordAdminPlacementEvidence: ["invalid_transition", "stale_revision"],
};
const FROZEN_OPERATION_IDS = FROZEN_PUBLIC_OPERATIONS.map(([, , , operationId]) => operationId);

// Each v1 operation declares one successful status and media type.
const FROZEN_SUCCESS_MEDIA_TYPE = "application/json";
const FROZEN_SUCCESS_RESPONSES = new Map([
  ["getCommerceCatalog", { status: "200", mediaType: "application/json" }],
  ["getCommerceBasket", { status: "200", mediaType: "application/json" }],
  ["putCommerceBasket", { status: "200", mediaType: "application/json" }],
  ["listCommerceOrders", { status: "200", mediaType: "application/json" }],
  ["createCommerceOrder", { status: "201", mediaType: "application/json" }],
  ["getCommerceOrder", { status: "200", mediaType: "application/json" }],
  ["listAdminCommerceOrders", { status: "200", mediaType: "application/json" }],
  ["getAdminCommerceOrder", { status: "200", mediaType: "application/json" }],
  ["decideAdminCommerceOrder", { status: "200", mediaType: "application/json" }],
  ["recordAdminPlacementEvidence", { status: "200", mediaType: "application/json" }],
]);

// Approved documentation prose. Section 1.1 of edge-and-service-http.md
// permits edits only to these exact `description` leaves, so they are the only
// keys removed from the structural projection. Pointers use RFC 6901 escaping
// and are built from raw property names, so a path key that itself starts with
// "/" remains one segment (`/paths/~1v1~1commerce~1catalog/get`).
const escapeDescriptionPointerSegment = (segment) =>
  String(segment).replaceAll("~", "~0").replaceAll("/", "~1");
const descriptionPointer = (...segments) =>
  segments.map((segment) => `/${escapeDescriptionPointerSegment(segment)}`).join("");
const appendDescriptionPointer = (pointer, segment) =>
  `${pointer}/${escapeDescriptionPointerSegment(segment)}`;
const displayDescriptionPointer = (pointer) =>
  pointer
    .split("/")
    .map((part) => part.replaceAll("~1", "/").replaceAll("~0", "~"))
    .join("/");

const APPROVED_DESCRIPTION_POINTERS = new Map([
  [
    "customer.openapi.yaml",
    new Set([
      descriptionPointer("info", "description"),
      descriptionPointer("components", "securitySchemes", "bearerAuth", "description"),
      descriptionPointer("paths", "/v1/commerce/orders", "post", "description"),
      descriptionPointer("paths", "/v1/commerce/orders/{orderId}", "get", "description"),
      descriptionPointer("x-commerce-error-wire", "description"),
      descriptionPointer("x-commerce-error-wire", "licensingNotFound", "description"),
      descriptionPointer("x-commerce-error-wire", "licensingConfirmation", "description"),
    ]),
  ],
  [
    "admin.openapi.yaml",
    new Set([
      descriptionPointer("info", "description"),
      descriptionPointer("components", "securitySchemes", "bearerAuth", "description"),
      descriptionPointer(
        "paths",
        "/v1/admin/commerce/tenants/{tenantId}/orders/{orderId}/decision",
        "post",
        "description",
      ),
      descriptionPointer(
        "paths",
        "/v1/admin/commerce/tenants/{tenantId}/orders/{orderId}/placement-evidence",
        "post",
        "description",
      ),
    ]),
  ],
]);

// Every `description` outside the approved prose set is structural. This
// manifest freezes the published prose, by SHA-256 of the exact string value,
// so an addition, removal or edit fails with the offending pointer instead of
// only a digest mismatch. The digests were computed from the same published v1
// contract at 32e6421d7595582600ceaa9411bc26454ee966d3 as the structural pins
// below; the checked-in documents must carry the same values. It is the
// actionable-diagnostics mirror of the pinned structural digest and is never
// regenerated from the document under validation.
const FROZEN_STRUCTURAL_DESCRIPTION_DIGESTS = new Map([
  [
    "customer.openapi.yaml",
    new Map([
      [
        "/paths/~1v1~1commerce~1catalog/get/description",
        "3b17b187aa7b11516c2917693baf6e367a411932dda50c3fbe9cd3b449483676",
      ],
      [
        "/paths/~1v1~1commerce~1catalog/get/responses/200/description",
        "389669d58b2b8571eab98ebd7e873c78ac6a691b4b24e742d97a0c4295bcc04e",
      ],
      [
        "/paths/~1v1~1commerce~1basket/get/description",
        "34fb13cdc28b8215e5d799028a1af296da0894ab0ab12a5bb26b6fdf3460347c",
      ],
      [
        "/paths/~1v1~1commerce~1basket/get/responses/200/description",
        "3e94453b32f60e2dbddb82777199a8ac3458a5b9f9b1ec3f12a839c304a15356",
      ],
      [
        "/paths/~1v1~1commerce~1basket/put/description",
        "f96ac9b985457b4ee44c1138644f3dcb7403a52081a6f76c74c1787a262479c1",
      ],
      [
        "/paths/~1v1~1commerce~1basket/put/responses/200/description",
        "35af891c37e6cd1cff0afe7545246d14d2718d28b1acf1239beade01feb798b9",
      ],
      [
        "/paths/~1v1~1commerce~1orders/get/description",
        "4106d85ad7a019df6a11c6e207918e12cb965e58e930cd3b925252101599420f",
      ],
      [
        "/paths/~1v1~1commerce~1orders/get/responses/200/description",
        "2d8faa6d0784c9370c2121915578e1865a3ee41534ac665a27e5805af9d0022b",
      ],
      [
        "/paths/~1v1~1commerce~1orders/get/x-commerce-paging-example/description",
        "5e27efdbfde913b0115d78f098c9a838e8a2445b95d127aa073d704bb256ebff",
      ],
      [
        "/paths/~1v1~1commerce~1orders/post/responses/201/description",
        "41a24a3b689e2099d5716644a0a9306820c4005cdd628f1f26dddec61b0aedc3",
      ],
      [
        "/paths/~1v1~1commerce~1orders~1{orderId}/get/responses/200/description",
        "ae7503dcac583d93128598c74efde63e6aa5bf701e6fdf97062dfa90941ffe0b",
      ],
      [
        "/components/schemas/Revision/description",
        "fffcfed85d7a0dc2020d209df1bf52ba72b4b6231baa94f99caf54eece48884b",
      ],
      [
        "/components/schemas/BasketRevision/description",
        "90c80883e7fb5b5204c185b5421f8048bb077dd3aa5f0d2b6616c3dcb72e2b65",
      ],
      [
        "/components/schemas/Money/properties/amountMinor/description",
        "846308a17bbf9b553ee4fe709d00482926478f4b33f849999485b8883c9b9801",
      ],
      [
        "/components/schemas/Money/properties/currency/description",
        "35a046d940bdf973227c7f1bdcaf50f54fa3b5905fb1d00d3b97a3d66ad4b615",
      ],
      [
        "/components/schemas/Tier/description",
        "c1f6e23cecbf388f96ffdbd9d795fca6aa8881413beeeb0148e4b38df8212955",
      ],
      [
        "/components/schemas/OrderStatus/description",
        "918e848578f4cba982c5fe75937abefc8525f58163afa301798c95270fb7d5f3",
      ],
      [
        "/components/schemas/Offer/properties/offerId/description",
        "d93c4e8b4cf90453d80285d230472b0588a67055d3cfee3cb6c8e5386e4bb816",
      ],
      [
        "/components/schemas/License/properties/document/description",
        "5546dd230b34cb5049e2cee14612c16bc2d04dc94be0bb1ea2a0ec4f80740984",
      ],
      [
        "/components/schemas/License/properties/keyId/description",
        "c9c78f46bb3a01b726514e3a19e8ae4aeeac460e63b12a65715645b179f5759a",
      ],
      [
        "/components/schemas/License/properties/expiresAt/description",
        "7c64f412ef9c8dbe1ddd512cb21a4ed979db2068afb2b38852a532615ebd7ec2",
      ],
      [
        "/components/responses/ValidationProblem/description",
        "3060c63f9e54f125c8b9ab0f60a36e215d53da8e67b59d11240bdcb8540f205a",
      ],
      [
        "/components/responses/Unauthenticated/description",
        "753236ef23a2543929650c22e77d659edabac3790e3c55a7bfdbe904d17a0abd",
      ],
      [
        "/components/responses/Forbidden/description",
        "c5293f8640061a42111eafa7b799e548036e559ec0d27afefb79daa755aeac2a",
      ],
      [
        "/components/responses/NotFound/description",
        "2f7c76f2aa0a208a4f34d7d88e5cff4d386c1679f5342b3bee2c9c1171d54bb4",
      ],
      [
        "/components/responses/StaleRevision/description",
        "161641fa1f321e2fe9ff13a093c55d4bbf51cb2688f027528c18b82c007d3880",
      ],
      [
        "/components/responses/IdempotencyConflict/description",
        "b2bfb3723e833866570d66b6e66dbef156005154d679e097e256047bedf2604d",
      ],
      [
        "/components/responses/InvalidTransition/description",
        "e1d1ad8d722a855ee9907cf3e5c42bcf5c2e3c0d2da1561c00f44814e2d9e4f0",
      ],
      [
        "/components/responses/Conflict/description",
        "41366f8fc55409eb8c378e7fa8cfba044c37ef6015637fe5ddfd07b89f4c8e76",
      ],
      [
        "/components/responses/UnsupportedOption/description",
        "42ce42fb4797647b74a32d0fa8a5012ce984074a91c7adb18183d7c3b602ac16",
      ],
      [
        "/components/responses/Unavailable/description",
        "197e021469c98b9af41fd2bea1e3f2ae09fac05d867b4d1b3e88b8a7d6697a2c",
      ],
    ]),
  ],
  [
    "admin.openapi.yaml",
    new Map([
      [
        "/paths/~1v1~1admin~1commerce~1tenants~1{tenantId}~1orders/get/description",
        "e0251b3eb375cea724155a1b82b901191626b9d8e2b0cf0d18eb5a28f93a0cbf",
      ],
      [
        "/paths/~1v1~1admin~1commerce~1tenants~1{tenantId}~1orders/get/responses/200/description",
        "0122fa184d02ace9ed9fe6ad1135c4b4409d87a5153bed4a4b3cad391cffa386",
      ],
      [
        "/paths/~1v1~1admin~1commerce~1tenants~1{tenantId}~1orders~1{orderId}/get/description",
        "9c44f3bc076f088c5ecab9984715d745a530193c2fc14410bbeb02a9dd61afab",
      ],
      [
        "/paths/~1v1~1admin~1commerce~1tenants~1{tenantId}~1orders~1{orderId}/get/responses/200/description",
        "9e18103e2b870b130584b0aa67d69d2550da29e69ffd8c2e5ff709384f418dd1",
      ],
      [
        "/paths/~1v1~1admin~1commerce~1tenants~1{tenantId}~1orders~1{orderId}~1decision/post/responses/200/description",
        "a59ddbf7d1c6c7dc17149801936694ca2ce7561e87d35ac73de831c8b15d7131",
      ],
      [
        "/paths/~1v1~1admin~1commerce~1tenants~1{tenantId}~1orders~1{orderId}~1placement-evidence/post/responses/200/description",
        "d410f301710e2144b6408f077f64ac06823002d0066dd9480bf5988654bc868c",
      ],
      [
        "/components/schemas/TenantId/description",
        "10bcb5e818a463983c908f790882f560b40b7af4ba8270d472fe3b2cfe07ba33",
      ],
      [
        "/components/schemas/Revision/description",
        "0f0fff8270b67889eb5196403caec67ef04ca38e54260987162719ae7025f755",
      ],
      [
        "/components/schemas/Money/properties/amountMinor/description",
        "846308a17bbf9b553ee4fe709d00482926478f4b33f849999485b8883c9b9801",
      ],
      [
        "/components/schemas/Money/properties/currency/description",
        "35a046d940bdf973227c7f1bdcaf50f54fa3b5905fb1d00d3b97a3d66ad4b615",
      ],
      [
        "/components/schemas/OrderStatus/description",
        "8b14e63e7254a3917db6b426151dec9c9026c14ca8abb1abcee280e0d842ebd6",
      ],
      [
        "/components/schemas/Fulfillment/properties/status/description",
        "8ce6913ca47b8f88b0cbfb30308a4a91b0146d0e38a05545644770eccccbf565",
      ],
      [
        "/components/schemas/DecisionRequest/properties/reason/description",
        "4577875cbb725f31bcb25302a8887ee7d5e1c12bae477315040ff27398b05fa4",
      ],
      [
        "/components/schemas/PlacementEvidenceRequest/properties/evidenceReference/description",
        "0159f513a975a33d8b32ec416d6c8461c8d87d8c01deb68a88c0277f567f8b6c",
      ],
      [
        "/components/responses/ValidationProblem/description",
        "3060c63f9e54f125c8b9ab0f60a36e215d53da8e67b59d11240bdcb8540f205a",
      ],
      [
        "/components/responses/Unauthenticated/description",
        "753236ef23a2543929650c22e77d659edabac3790e3c55a7bfdbe904d17a0abd",
      ],
      [
        "/components/responses/Forbidden/description",
        "df0918de331a2f667e78c439f26bb561a268cf251d7124ec1881d0c2f294df85",
      ],
      [
        "/components/responses/NotFound/description",
        "2f7c76f2aa0a208a4f34d7d88e5cff4d386c1679f5342b3bee2c9c1171d54bb4",
      ],
      [
        "/components/responses/Conflict/description",
        "3d6298a3f668ac08bb6b3cf3bb782bd4c518ebf24e13c22b1e81b2bc044f169f",
      ],
      [
        "/components/responses/Unavailable/description",
        "197e021469c98b9af41fd2bea1e3f2ae09fac05d867b4d1b3e88b8a7d6697a2c",
      ],
    ]),
  ],
]);

// Structural freeze of the published v1 OpenAPI documents.
//
// The digest is the SHA-256 of the canonical structural projection: object keys
// sorted recursively, exactly the approved `description` leaves above removed,
// and every other value preserved. The pinned values were computed from the
// published v1 contract at 32e6421d7595582600ceaa9411bc26454ee966d3, and the
// checked-in documents must project to the same values. Editing an approved
// prose leaf does not change this digest; adding, removing or editing any
// other description does.
const CUSTOMER_STRUCTURE_SHA256 =
  "33e0448427f38beb88af62933580e46284c46a2d1a6af0d2b05271fea271bc8d";
const ADMIN_STRUCTURE_SHA256 = "321df8d16aafc210e7314ad3d7ceea2f638a6d974d90d28561c7eced6cdf3d00";
const FROZEN_OPENAPI_STRUCTURE_DIGESTS = new Map([
  ["customer.openapi.yaml", CUSTOMER_STRUCTURE_SHA256],
  ["admin.openapi.yaml", ADMIN_STRUCTURE_SHA256],
]);

// The inventory half of the per-operation allowlist: exactly one entry for
// every frozen operation, no extra entries, and the specified 409 code sets.
function assertFrozenOperationErrorInventory() {
  assert.equal(
    FROZEN_OPERATION_ERROR_CODES.size,
    FROZEN_OPERATION_IDS.length,
    `frozen per-operation error allowlist must contain exactly one entry for each of the ${FROZEN_OPERATION_IDS.length} frozen operations; found ${FROZEN_OPERATION_ERROR_CODES.size} entries`,
  );
  const configured = [...FROZEN_OPERATION_ERROR_CODES.keys()];
  const missing = FROZEN_OPERATION_IDS.filter(
    (operationId) => !FROZEN_OPERATION_ERROR_CODES.has(operationId),
  );
  const unexpected = configured.filter(
    (operationId) => !FROZEN_OPERATION_IDS.includes(operationId),
  );
  assert.deepEqual(
    [...configured].sort(),
    [...FROZEN_OPERATION_IDS].sort(),
    `frozen per-operation error allowlist must name exactly the frozen operations ${JSON.stringify([...FROZEN_OPERATION_IDS].sort())}; missing ${JSON.stringify(missing)}, unexpected ${JSON.stringify(unexpected)}`,
  );
  const configured409 = Object.fromEntries(
    configured
      .filter((operationId) => FROZEN_OPERATION_ERROR_CODES.get(operationId)["409"])
      .map((operationId) => [
        operationId,
        [...FROZEN_OPERATION_ERROR_CODES.get(operationId)["409"]].sort(),
      ]),
  );
  assert.deepEqual(
    configured409,
    FROZEN_OPERATION_409_CODES,
    `frozen per-operation error allowlist must pin exactly the specified 409 code sets; found ${JSON.stringify(configured409)}`,
  );
}

// The per-operation half: the operation must declare every allowlisted status,
// every declared error status must be allowlisted, and every allowlisted code
// must keep its global status mapping.
function assertOperationErrorAllowlist(operationLabel, operationId, operation) {
  const allowlist = FROZEN_OPERATION_ERROR_CODES.get(operationId);
  assert.ok(
    allowlist,
    `${operationLabel} has no per-operation error allowlist entry; ${operationId} is not a frozen operation in FROZEN_OPERATION_ERROR_CODES`,
  );
  const declaredStatuses = Object.keys(operation.responses ?? {});
  const allowedStatuses = Object.keys(allowlist);
  for (const status of allowedStatuses) {
    const codes = allowlist[status];
    assert.ok(
      declaredStatuses.includes(status),
      `${operationLabel} per-operation error allowlist declares status ${status} with codes ${JSON.stringify(codes)}, but the operation responses are missing ${JSON.stringify([status])}; declared statuses ${JSON.stringify(declaredStatuses)} and allowlisted statuses ${JSON.stringify(allowedStatuses)}`,
    );
  }
  const declaredErrorStatuses = declaredStatuses.filter((status) => /^[45]\d\d$/u.test(status));
  for (const status of declaredErrorStatuses)
    assert.ok(
      Object.hasOwn(allowlist, status),
      `${operationLabel} declares error response status ${status}, but the per-operation error allowlist has no entry for it; allowed error statuses ${JSON.stringify(allowedStatuses)}`,
    );
  for (const [status, codes] of Object.entries(allowlist)) {
    assert.ok(
      Array.isArray(codes) && codes.length > 0,
      `${operationLabel} per-operation error allowlist status ${status} must map to a nonempty code list; found ${JSON.stringify(codes)}`,
    );
    for (const code of codes)
      assert.equal(
        PROBLEM_CODES.get(code),
        Number(status),
        `${operationLabel} per-operation error allowlist maps status ${status} to code ${code}, but the global problem code table does not define ${code} at HTTP status ${status}; operation codes ${JSON.stringify(codes)}`,
      );
  }
}

// Resolve a fragment reference inside the validated document only. External
// files, URLs, embedded base URIs and unresolved anchors are outside the
// validated boundary: admitting any of them would let the published OpenAPI
// describe a schema this verifier never inspected.
function pointerValue(document, pointer) {
  const parts = pointer
    .split("/")
    .slice(1)
    .map((part) => part.replaceAll("~1", "/").replaceAll("~0", "~"));
  let current = document;
  for (const part of parts) {
    if (current === null || typeof current !== "object" || !Object.hasOwn(current, part))
      return undefined;
    current = current[part];
  }
  return current;
}

function collectDocumentAnchors(document) {
  const anchors = new Set();
  const visit = (node) => {
    if (!node || typeof node !== "object") return;
    if (Array.isArray(node)) {
      for (const child of node) visit(child);
      return;
    }
    for (const key of ["$anchor", "$dynamicAnchor"])
      if (typeof node[key] === "string") anchors.add(node[key]);
    for (const child of Object.values(node)) visit(child);
  };
  visit(document);
  return anchors;
}

// OpenAPI 3.1 schema references must resolve inside the validated document,
// including dynamic references and anchors. A base-URI change ($id) would
// retarget resolution outside this boundary, so it fails closed too.
function assertLocalReferenceBoundary(document, label) {
  const anchors = collectDocumentAnchors(document);
  const assertReference = (reference, pointer) => {
    assert.equal(
      typeof reference,
      "string",
      `${label} ${pointer} must be a string reference; found ${JSON.stringify(reference)}`,
    );
    assert.match(
      reference,
      /^#/u,
      `${label} ${pointer} reference ${JSON.stringify(reference)} must resolve inside the validated document; external files, URLs and base-URI changes are outside the validated boundary`,
    );
    if (reference === "#") return;
    if (reference.startsWith("#/")) {
      assert.notEqual(
        pointerValue(document, reference),
        undefined,
        `${label} ${pointer} reference ${reference} does not resolve inside the validated document`,
      );
      return;
    }
    const anchor = reference.slice(1);
    assert.ok(
      anchors.has(anchor),
      `${label} ${pointer} reference ${JSON.stringify(reference)} has no $anchor or $dynamicAnchor named ${anchor} inside the validated document`,
    );
  };
  const visit = (node, pointer) => {
    if (!node || typeof node !== "object") return;
    if (Array.isArray(node)) {
      for (const [index, child] of node.entries()) visit(child, `${pointer}/${index}`);
      return;
    }
    for (const [key, value] of Object.entries(node)) {
      const childPointer = `${pointer}/${key}`;
      if (key === "$id")
        assert.fail(
          `${label} ${childPointer} declares $id, which changes the base URI; every OpenAPI 3.1 schema reference must resolve inside the validated document instead of being retargeted outside it`,
        );
      if (key === "$ref" || key === "$dynamicRef") assertReference(value, childPointer);
      visit(value, childPointer);
    }
  };
  visit(document, "$");
}

function resolveResponseObject(document, response, label) {
  let current = response;
  const seen = new Set();
  while (
    current &&
    typeof current === "object" &&
    !Array.isArray(current) &&
    current.$ref !== undefined
  ) {
    const reference = current.$ref;
    assert.equal(
      typeof reference,
      "string",
      `${label} response $ref must be a string; found ${JSON.stringify(reference)}`,
    );
    assert.match(
      reference,
      /^#\//u,
      `${label} response $ref ${JSON.stringify(reference)} must resolve inside the validated document; external files, URLs and base-URI changes are outside the validated boundary`,
    );
    assert.ok(!seen.has(reference), `${label} response $ref ${reference} is cyclic`);
    seen.add(reference);
    const target = pointerValue(document, reference);
    assert.ok(
      target && typeof target === "object" && !Array.isArray(target),
      `${label} response $ref ${reference} does not resolve inside the validated document`,
    );
    current = target;
  }
  assert.ok(
    current && typeof current === "object" && !Array.isArray(current),
    `${label} must be a Response Object; found ${JSON.stringify(current)}`,
  );
  return current;
}

// Validate a success body against the schema actually mounted at the frozen
// success response, not just the component example's semantic mapping. A
// missing response, a response without the frozen media type, or a non-object
// schema fails under the supplied label before any body is materialized.
export function assertCommerceSuccessBody(document, operation, status, mediaType, body, label) {
  const response = resolveResponseObject(document, operation.responses?.[String(status)], label);
  const schema = response.content?.[mediaType]?.schema;
  assert.ok(
    schema && typeof schema === "object" && !Array.isArray(schema),
    `${label} is missing or invalid`,
  );
  assertMatches(document, schema, body, label);
}

function resolveExampleValue(document, example, label) {
  let current = example;
  const seen = new Set();
  while (
    current &&
    typeof current === "object" &&
    !Array.isArray(current) &&
    current.$ref !== undefined
  ) {
    const reference = current.$ref;
    assert.equal(
      typeof reference,
      "string",
      `${label} example $ref must be a string; found ${JSON.stringify(reference)}`,
    );
    assert.match(
      reference,
      /^#\//u,
      `${label} example $ref ${JSON.stringify(reference)} must resolve inside the validated document; external files, URLs and base-URI changes are outside the validated boundary`,
    );
    assert.ok(!seen.has(reference), `${label} example $ref ${reference} is cyclic`);
    seen.add(reference);
    current = pointerValue(document, reference);
    assert.ok(
      current && typeof current === "object" && !Array.isArray(current),
      `${label} example $ref ${reference} does not resolve inside the validated document`,
    );
  }
  assert.ok(
    current && typeof current === "object" && !Array.isArray(current),
    `${label} must be an Example Object; found ${JSON.stringify(current)}`,
  );
  assert.equal(
    Object.hasOwn(current, "externalValue"),
    false,
    `${label} must not use externalValue; examples must be inline in the validated document`,
  );
  assert.ok(Object.hasOwn(current, "value"), `${label} must mount an inline example value`);
  return current.value;
}

function assertNoWebhooks(document, label) {
  assert.equal(
    Object.hasOwn(document, "webhooks"),
    false,
    `${label} OpenAPI must not declare webhooks; the frozen public v1 wire has exactly ten path operations and no webhook operations; found ${JSON.stringify(Object.keys(document.webhooks ?? {}))}`,
  );
  assert.equal(
    Object.hasOwn(document.components ?? {}, "callbacks"),
    false,
    `${label} OpenAPI components must not declare callbacks; the frozen public v1 wire has no callback operations; found ${JSON.stringify(Object.keys(document.components?.callbacks ?? {}))}`,
  );
}

function assertNoOperationCallbacks(operationLabel, operation) {
  assert.equal(
    Object.hasOwn(operation, "callbacks"),
    false,
    `${operationLabel} must not declare callbacks; the frozen public v1 wire has no callback operations; found ${JSON.stringify(Object.keys(operation.callbacks ?? {}))}`,
  );
}

function assertFrozenSuccessInventory() {
  const configured = [...FROZEN_SUCCESS_RESPONSES.keys()];
  const missing = FROZEN_OPERATION_IDS.filter(
    (operationId) => !FROZEN_SUCCESS_RESPONSES.has(operationId),
  );
  const unexpected = configured.filter(
    (operationId) => !FROZEN_OPERATION_IDS.includes(operationId),
  );
  assert.equal(
    FROZEN_SUCCESS_RESPONSES.size,
    FROZEN_OPERATION_IDS.length,
    `frozen success surface must contain exactly one entry for each of the ${FROZEN_OPERATION_IDS.length} frozen operations; found ${FROZEN_SUCCESS_RESPONSES.size} entries; missing ${JSON.stringify(missing)}, unexpected ${JSON.stringify(unexpected)}`,
  );
  assert.deepEqual(
    [...configured].sort(),
    [...FROZEN_OPERATION_IDS].sort(),
    `frozen success surface must name exactly the frozen operations ${JSON.stringify([...FROZEN_OPERATION_IDS].sort())}; missing ${JSON.stringify(missing)}, unexpected ${JSON.stringify(unexpected)}`,
  );
  for (const [edge, method, route, operationId, statuses] of FROZEN_PUBLIC_OPERATIONS) {
    const frozen = FROZEN_SUCCESS_RESPONSES.get(operationId);
    const successStatuses = statuses.filter((status) => /^2\d\d$/u.test(status));
    assert.deepEqual(
      successStatuses,
      [frozen.status],
      `frozen success surface for ${edge} ${method} ${route} (${operationId}) must be the only 2xx status in the frozen response status set; found ${JSON.stringify(successStatuses)} and declared ${frozen.status}`,
    );
    assert.equal(
      frozen.mediaType,
      FROZEN_SUCCESS_MEDIA_TYPE,
      `frozen success surface for ${operationId} must use the frozen success media type ${FROZEN_SUCCESS_MEDIA_TYPE}; found ${frozen.mediaType}`,
    );
  }
}

// Reject contract drift here, before a client consumes the published schema.
function assertFrozenSuccessResponse(document, operationLabel, operationId, operation) {
  const frozen = FROZEN_SUCCESS_RESPONSES.get(operationId);
  assert.ok(
    frozen,
    `${operationLabel} has no frozen success surface entry; ${operationId} is not a frozen operation in FROZEN_SUCCESS_RESPONSES`,
  );
  const declaredStatuses = Object.keys(operation.responses ?? {});
  const successStatuses = declaredStatuses.filter((status) => /^2\d\d$/u.test(status));
  assert.deepEqual(
    successStatuses,
    [frozen.status],
    `${operationLabel} must declare exactly one 2xx response at the frozen success status ${frozen.status} and no other 2xx status; found 2xx statuses ${JSON.stringify(successStatuses)} among ${JSON.stringify(declaredStatuses)}`,
  );
  const response = resolveResponseObject(
    document,
    operation.responses[frozen.status],
    `${operationLabel} ${frozen.status} success response`,
  );
  const content = response.content;
  assert.ok(
    content && typeof content === "object" && !Array.isArray(content),
    `${operationLabel} ${frozen.status} success response must declare content with the frozen success media type ${frozen.mediaType}; found ${JSON.stringify(content)}`,
  );
  const mediaTypes = Object.keys(content);
  const missing = mediaTypes.includes(frozen.mediaType) ? [] : [frozen.mediaType];
  const additional = mediaTypes.filter((mediaType) => mediaType !== frozen.mediaType);
  assert.deepEqual(
    mediaTypes,
    [frozen.mediaType],
    `${operationLabel} ${frozen.status} success content must be exactly the frozen success media type ${frozen.mediaType} and nothing else; missing ${JSON.stringify(missing)}, additional media types ${JSON.stringify(additional)}; found ${JSON.stringify(mediaTypes)}`,
  );
  const schema = content[frozen.mediaType]?.schema;
  if (schema && typeof schema === "object" && !Array.isArray(schema))
    assert.notEqual(
      schema.$ref,
      "#/components/schemas/Problem",
      `${operationLabel} ${frozen.status} ${frozen.mediaType} success response must not mount the Problem schema; a successful upstream response cannot carry a Problem body`,
    );
}

// Every mounted error response must advertise exactly the per-operation
// allowlist codes for its status. Checking only the response status keys would
// let a same-status component swap (for example mounting Conflict where
// StaleRevision is required) advertise a code the edge must reject. The mounted
// example values are also checked against the Problem schema, the response
// status and the code's frozen status mapping.
function assertMountedProblemResponses(document, operationLabel, operationId, operation) {
  const allowlist = FROZEN_OPERATION_ERROR_CODES.get(operationId);
  assert.ok(
    allowlist,
    `${operationLabel} has no per-operation error allowlist entry; ${operationId} is not a frozen operation in FROZEN_OPERATION_ERROR_CODES`,
  );
  const problemSchema = document.components?.schemas?.Problem;
  assert.ok(problemSchema, `${operationLabel} document must define components.schemas.Problem`);
  for (const [status, codes] of Object.entries(allowlist)) {
    const declared = operation.responses?.[status];
    assert.ok(
      declared,
      `${operationLabel} per-operation error allowlist status ${status} has no mounted response`,
    );
    const response = resolveResponseObject(
      document,
      declared,
      `${operationLabel} Problem response ${status}`,
    );
    const content = response.content;
    assert.ok(
      content && typeof content === "object" && !Array.isArray(content),
      `${operationLabel} Problem response ${status} must declare content; found ${JSON.stringify(content)}`,
    );
    const mediaTypes = Object.keys(content);
    const missingMedia = mediaTypes.includes("application/problem+json")
      ? []
      : ["application/problem+json"];
    const additionalMedia = mediaTypes.filter(
      (mediaType) => mediaType !== "application/problem+json",
    );
    assert.deepEqual(
      mediaTypes,
      ["application/problem+json"],
      `${operationLabel} Problem response ${status} content must be exactly ["application/problem+json"]; missing ${JSON.stringify(missingMedia)}, additional media types ${JSON.stringify(additionalMedia)}; found ${JSON.stringify(mediaTypes)}`,
    );
    const media = content["application/problem+json"];
    assert.equal(
      media?.schema?.$ref,
      "#/components/schemas/Problem",
      `${operationLabel} Problem response ${status} must mount the Problem component schema at #/components/schemas/Problem; found ${JSON.stringify(media?.schema)}`,
    );
    const examples = media?.examples;
    assert.ok(
      examples &&
        typeof examples === "object" &&
        !Array.isArray(examples) &&
        Object.keys(examples).length > 0,
      `${operationLabel} Problem response ${status} must mount at least one example`,
    );
    const mountedCodes = new Set();
    for (const [slot, example] of Object.entries(examples)) {
      const label = `${operationLabel} Problem response ${status} example ${slot}`;
      const value = resolveExampleValue(document, example, label);
      assert.ok(
        value !== null && typeof value === "object" && !Array.isArray(value),
        `${label} value must be a Problem object`,
      );
      assert.equal(
        value.status,
        Number(status),
        `${label} status must equal the mounted response status ${status}; found ${JSON.stringify(value.status)}`,
      );
      assert.equal(
        typeof value.code,
        "string",
        `${label} code must be a string; found ${JSON.stringify(value.code)}`,
      );
      assertMatches(document, problemSchema, value, label);
      mountedCodes.add(value.code);
    }
    const expected = [...new Set(codes)].sort();
    const observed = [...mountedCodes].sort();
    const missing = expected.filter((code) => !mountedCodes.has(code));
    const disallowed = observed.filter((code) => !expected.includes(code));
    assert.deepEqual(
      observed,
      expected,
      `${operationLabel} Problem response ${status} must advertise exactly the per-operation allowlist codes ${JSON.stringify(expected)}; mounted ${JSON.stringify(observed)}, missing ${JSON.stringify(missing)}, disallowed ${JSON.stringify(disallowed)}`,
    );
  }
}

// Each approved description is a permission to edit documentation prose, not a
// permission to delete it: the leaf must still exist as nonblank text. Every
// other description is structural. The frozen baseline below names the exact
// offending pointer, so an addition, removal or edit reports the construct
// instead of only the opaque digest mismatch.
function collectDescriptionLeaves(value, pointer = "", leaves = new Map()) {
  if (Array.isArray(value)) {
    value.forEach((item, index) => {
      collectDescriptionLeaves(item, appendDescriptionPointer(pointer, index), leaves);
    });
    return leaves;
  }
  if (!value || typeof value !== "object") return leaves;
  for (const key of Object.keys(value)) {
    const next = appendDescriptionPointer(pointer, key);
    if (key === "description") {
      leaves.set(next, value[key]);
      continue;
    }
    collectDescriptionLeaves(value[key], next, leaves);
  }
  return leaves;
}

function assertApprovedDescriptionSurface(document, file) {
  const approved = APPROVED_DESCRIPTION_POINTERS.get(file);
  const frozen = FROZEN_STRUCTURAL_DESCRIPTION_DIGESTS.get(file);
  assert.ok(approved, `${file} has no approved description prose allowlist`);
  assert.ok(frozen, `${file} has no frozen structural description baseline`);
  const editable = JSON.stringify([...approved].map(displayDescriptionPointer));
  for (const pointer of approved) {
    const value = pointerValue(document, pointer);
    const shown = displayDescriptionPointer(pointer);
    assert.equal(
      typeof value,
      "string",
      `${file} approved description ${shown} must exist as documentation prose; found ${JSON.stringify(value)}`,
    );
    assert.notEqual(
      value.trim(),
      "",
      `${file} approved description ${shown} must be nonblank documentation prose`,
    );
  }
  const observed = collectDescriptionLeaves(document);
  for (const [pointer, digest] of frozen) {
    const shown = displayDescriptionPointer(pointer);
    assert.ok(
      observed.has(pointer),
      `${file} non-approved description ${shown} is structural and may not be removed; the only editable description prose paths are ${editable}`,
    );
    const value = observed.get(pointer);
    assert.equal(
      typeof value,
      "string",
      `${file} non-approved description ${shown} must be a string; found ${JSON.stringify(value)}`,
    );
    const actual = createHash("sha256").update(value).digest("hex");
    assert.equal(
      actual,
      digest,
      `${file} non-approved description ${shown} is structural and must not change (published v1 prose sha256 ${digest}; found ${actual}); the only editable description prose paths are ${editable}`,
    );
  }
  for (const pointer of observed.keys())
    assert.ok(
      approved.has(pointer) || frozen.has(pointer),
      `${file} non-approved description ${displayDescriptionPointer(pointer)} is structural and may not be added; the only editable description prose paths are ${editable}`,
    );
}

// The structural digest excludes only the approved prose leaves, so every other
// part of the document is frozen: paths, verbs, operations, callbacks,
// parameters, responses, media types, schemas, examples, extensions, servers
// and security. The description surface check runs first so a mutated prose
// leaf names its pointer instead of only changing the digest.
function canonicalStructure(value, approved, pointer = "") {
  if (Array.isArray(value))
    return value.map((item, index) => canonicalStructure(item, approved, `${pointer}/${index}`));
  if (value && typeof value === "object") {
    // A null prototype keeps every parsed member an own data property. A plain
    // object literal would route a member named `__proto__` through the
    // inherited setter, silently dropping it from the projection instead of
    // freezing it.
    const projected = Object.create(null);
    for (const key of Object.keys(value).sort()) {
      const next = appendDescriptionPointer(pointer, key);
      if (key === "description" && approved.has(next)) continue;
      projected[key] = canonicalStructure(value[key], approved, next);
    }
    return projected;
  }
  return value;
}

// The structural digest is shared with the tests so the published pins and the
// fixture variants apply exactly the same approved-prose projection.
export function commerceStructureDigest(document, file) {
  const approved = APPROVED_DESCRIPTION_POINTERS.get(file);
  assert.ok(approved, `${file} has no approved description prose allowlist`);
  return createHash("sha256")
    .update(JSON.stringify(canonicalStructure(document, approved)))
    .digest("hex");
}

function assertFrozenOpenApiStructure(document, file, structureDigests) {
  assertApprovedDescriptionSurface(document, file);
  const expected = structureDigests.get(file);
  assert.ok(expected, `${file} has no active structural digest pin`);
  const approved = APPROVED_DESCRIPTION_POINTERS.get(file);
  assert.ok(approved, `${file} has no approved description prose allowlist`);
  const editable = JSON.stringify([...approved].map(displayDescriptionPointer));
  const actual = commerceStructureDigest(document, file);
  assert.equal(
    actual,
    expected,
    `${file} structural digest ${actual} must equal the published v1 contract structure ${expected}; this projection excludes only the approved description prose paths ${editable}, so any other change to paths, verbs, operations, callbacks, parameters, responses, media types, schemas, examples, extensions, servers or security is structural drift`,
  );
}

function schemaErrors(schema, value, pointer = "$", seen = new Set(), document) {
  if (schema.$ref) {
    assert.ok(!seen.has(schema.$ref), `cyclic schema reference ${schema.$ref}`);
    const next = new Set(seen).add(schema.$ref);
    const target = schema.$ref
      .split("/")
      .slice(1)
      .map((part) => part.replaceAll("~1", "/").replaceAll("~0", "~"))
      .reduce((current, key) => current?.[key], document);
    assert.ok(target, `unresolved schema reference ${schema.$ref}`);
    const { $ref, ...siblings } = schema;
    return [
      ...schemaErrors(target, value, pointer, next, document),
      ...schemaErrors(siblings, value, pointer, next, document),
    ];
  }

  const errors = [];
  if (schema.allOf)
    for (const member of schema.allOf)
      errors.push(...schemaErrors(member, value, pointer, seen, document));
  if (schema.oneOf) {
    const matches = schema.oneOf.filter(
      (member) => schemaErrors(member, value, pointer, seen, document).length === 0,
    );
    if (matches.length !== 1)
      errors.push(`${pointer} must match exactly one oneOf branch; matched ${matches.length}`);
  }
  if (schema.const !== undefined && value !== schema.const)
    errors.push(`${pointer} must equal ${JSON.stringify(schema.const)}`);
  if (schema.type) {
    const types = Array.isArray(schema.type) ? schema.type : [schema.type];
    const matches = types.some((type) =>
      type === "null"
        ? value === null
        : type === "object"
          ? value !== null && typeof value === "object" && !Array.isArray(value)
          : type === "array"
            ? Array.isArray(value)
            : type === "integer"
              ? Number.isInteger(value)
              : type === "number"
                ? typeof value === "number" && Number.isFinite(value)
                : typeof value === type,
    );
    if (!matches) return [`${pointer} must be ${types.join(" or ")}`];
  }
  if (
    schema.type === "object" &&
    value !== null &&
    typeof value === "object" &&
    !Array.isArray(value)
  ) {
    for (const required of schema.required ?? [])
      if (!Object.hasOwn(value, required)) errors.push(`${pointer}.${required} is required`);
    for (const [key, child] of Object.entries(schema.properties ?? {}))
      if (Object.hasOwn(value, key))
        errors.push(...schemaErrors(child, value[key], `${pointer}.${key}`, seen, document));
    if (schema.additionalProperties === false)
      for (const key of Object.keys(value))
        if (!Object.hasOwn(schema.properties ?? {}, key))
          errors.push(`${pointer}.${key} is not allowed`);
  }
  if (schema.type === "array" && Array.isArray(value)) {
    if (schema.minItems !== undefined && value.length < schema.minItems)
      errors.push(`${pointer} must have at least ${schema.minItems} items`);
    if (schema.maxItems !== undefined && value.length > schema.maxItems)
      errors.push(`${pointer} must have at most ${schema.maxItems} items`);
    if (schema.uniqueItems) {
      const serialized = value.map((entry) => JSON.stringify(entry));
      if (new Set(serialized).size !== serialized.length)
        errors.push(`${pointer} must not contain duplicate items`);
    }
    for (const [index, item] of value.entries()) {
      const child = schema.prefixItems?.[index] ?? schema.items;
      if (child === false) errors.push(`${pointer}[${index}] is not allowed`);
      else if (child && child !== true)
        errors.push(...schemaErrors(child, item, `${pointer}[${index}]`, seen, document));
    }
  }
  if (schema.enum && !schema.enum.includes(value))
    errors.push(
      `${pointer} must be one of ${schema.enum.map((entry) => JSON.stringify(entry)).join(", ")}`,
    );
  if (typeof value === "string") {
    if (schema.pattern && !new RegExp(schema.pattern, "u").test(value))
      errors.push(`${pointer} does not match ${schema.pattern}`);
    if (schema.format === "uuid" && !UUID.test(value))
      errors.push(`${pointer} must be a lowercase UUID`);
    if (schema.minLength !== undefined && value.length < schema.minLength)
      errors.push(`${pointer} is shorter than ${schema.minLength}`);
    if (schema.maxLength !== undefined && value.length > schema.maxLength)
      errors.push(`${pointer} is longer than ${schema.maxLength}`);
    if (
      schema.format === "date-time" &&
      (!value.endsWith("Z") || !Number.isFinite(Date.parse(value)))
    )
      errors.push(`${pointer} must be an RFC 3339 UTC timestamp ending in Z`);
  }
  if (typeof value === "number") {
    if (schema.minimum !== undefined && value < schema.minimum)
      errors.push(`${pointer} is below ${schema.minimum}`);
    if (schema.maximum !== undefined && value > schema.maximum)
      errors.push(`${pointer} is above ${schema.maximum}`);
  }
  return errors;
}

function assertMatches(document, schema, value, label) {
  const errors = schemaErrors(schema, value, "$", new Set(), document);
  assert.deepEqual(errors, [], `${label}: ${errors.join("; ")}`);
}

const HTTP_METHODS = ["get", "put", "post", "delete", "patch", "head", "options", "trace"];

function operationsOf(document, label = "OpenAPI") {
  const operations = [];
  for (const [route, pathItem] of Object.entries(document.paths ?? {})) {
    if (!pathItem || typeof pathItem !== "object" || Array.isArray(pathItem)) continue;
    assert.equal(
      Object.hasOwn(pathItem, "$ref"),
      false,
      `${label} path ${route} must be an inline Path Item; Path Item references are not allowed in the frozen public documents because a referenced path could bypass the route, bearer and effective-origin checks`,
    );
    for (const method of HTTP_METHODS) {
      const operation = pathItem[method];
      if (!operation || typeof operation !== "object" || Array.isArray(operation)) continue;
      assert.ok(
        typeof operation.operationId === "string" && operation.operationId.trim().length > 0,
        `${label} operation ${method.toUpperCase()} ${route} must declare an operationId`,
      );
      operations.push({ method, route, operation });
    }
  }
  return operations;
}

function assertBearerAuthScheme(document, label) {
  const bearerAuth = document.components?.securitySchemes?.bearerAuth;
  assert.ok(
    bearerAuth && typeof bearerAuth === "object" && !Array.isArray(bearerAuth),
    `${label} must declare components.securitySchemes.bearerAuth as an HTTP bearer scheme`,
  );
  const expected = { type: "http", scheme: "bearer", bearerFormat: "JWT" };
  const { description, ...declared } = bearerAuth;
  assert.deepEqual(
    declared,
    expected,
    `${label} components.securitySchemes.bearerAuth must declare exactly the HTTP bearer semantics ${JSON.stringify(expected)} and may add only a description string; found ${JSON.stringify(bearerAuth)}`,
  );
  if (Object.hasOwn(bearerAuth, "description"))
    assert.equal(
      typeof description,
      "string",
      `${label} components.securitySchemes.bearerAuth description must be a string`,
    );
}

// Public clients only ever call the frozen edge origin. OpenAPI lets a path or
// an operation override the document servers, so the verifier walks every
// declaration and every operation's effective servers instead of trusting the
// document-level first entry.
function assertFrozenEdgeOrigin(document, label) {
  const frozen = JSON.stringify(FROZEN_PUBLIC_SERVERS);
  assert.deepEqual(
    document.servers,
    FROZEN_PUBLIC_SERVERS,
    `${label} document-level servers must be exactly ${frozen}: one frozen HTTPS origin with no variables and no second entry; found ${JSON.stringify(document.servers)}`,
  );
  for (const [route, pathItem] of Object.entries(document.paths ?? {})) {
    if (!pathItem || typeof pathItem !== "object" || Array.isArray(pathItem)) continue;
    const operations = HTTP_METHODS.map((method) => [method, pathItem[method]]).filter(
      ([, operation]) => operation && typeof operation === "object" && !Array.isArray(operation),
    );
    for (const [method, operation] of operations) {
      const operationLabel = `${label} operation ${operation.operationId} (${method.toUpperCase()} ${route})`;
      const effective = operation.servers ?? pathItem.servers ?? document.servers;
      assert.deepEqual(
        effective,
        FROZEN_PUBLIC_SERVERS,
        `${operationLabel} effective servers must be exactly ${frozen}: a single entry, the exact HTTPS URL, no variables, no second server and no path- or operation-level override; document ${JSON.stringify(document.servers)}, path ${JSON.stringify(pathItem.servers)} and operation ${JSON.stringify(operation.servers)} resolve to ${JSON.stringify(effective)}`,
      );
      assert.equal(
        Object.hasOwn(operation, "servers"),
        false,
        `${operationLabel} must not declare an operation-level server override; the frozen origin ${frozen} is inherited from the path or document; found operation servers ${JSON.stringify(operation.servers)}`,
      );
    }
    if (Object.hasOwn(pathItem, "servers")) {
      const operationIds =
        operations.map(([, { operationId }]) => operationId).join(", ") || "(none declared)";
      assert.deepEqual(
        pathItem.servers,
        FROZEN_PUBLIC_SERVERS,
        `${label} path ${route} must not declare a path-level server override for operation(s) ${operationIds}; the frozen origin ${frozen} is inherited from the document; found path servers ${JSON.stringify(pathItem.servers)}`,
      );
      // The equality check above keeps the effective-origin diagnostic for a
      // non-frozen override; a value equal to the frozen origin used to pass
      // here, so every path-level servers key is structurally rejected.
      assert.fail(
        `${label} path ${route} must not declare path-level servers for operation(s) ${operationIds}: path-level server declarations are frozen out regardless of value, so every operation inherits the document-level frozen origin ${frozen}; found path servers ${JSON.stringify(pathItem.servers)}`,
      );
    }
  }
}

function collectPropertyNames(schemas) {
  const names = new Set();
  const visit = (node) => {
    if (!node || typeof node !== "object") return;
    if (Array.isArray(node)) {
      for (const entry of node) visit(entry);
      return;
    }
    if (node.properties && typeof node.properties === "object")
      for (const key of Object.keys(node.properties)) {
        names.add(key);
        visit(node.properties[key]);
      }
    for (const key of ["items", "oneOf", "allOf", "anyOf", "additionalProperties", "prefixItems"])
      visit(node[key]);
  };
  visit(schemas);
  return names;
}

function fixturePayload(fixture) {
  if (fixture.kind === "checkoutCreated") return fixture.response;
  return fixture[Object.keys(fixture).find((key) => key !== "kind")];
}

const CUSTOMER_FORBIDDEN = new Set([
  "tenantId",
  "actorId",
  "payment",
  "approval",
  "fulfillment",
  "audit",
  "paidThrough",
  "evidenceReference",
  "failureCode",
  "desiredRevision",
  "idempotencyKey",
]);
const ADMIN_FORBIDDEN = new Set([
  "license",
  "checkoutUrl",
  "secretReference",
  "connectionString",
  "stripeCustomerId",
  "stripeSessionId",
  "stripeInvoiceId",
  "stripeSubscriptionId",
  "stripePriceId",
  "providerCustomerId",
  "providerSessionId",
  "providerInvoiceId",
  "providerSubscriptionId",
  "providerPriceId",
  "providerReference",
  "rawProviderReference",
  "desiredRevision",
]);

function assertProjection(value, forbidden, label) {
  if (!value || typeof value !== "object") return;
  if (Array.isArray(value)) {
    for (const [index, child] of value.entries())
      assertProjection(child, forbidden, `${label}[${index}]`);
    return;
  }
  for (const [key, child] of Object.entries(value)) {
    assert.ok(!forbidden.has(key), `${label}.${key} is forbidden in this projection`);
    assertProjection(child, forbidden, `${label}.${key}`);
  }
}

// Edge topology drives the public route inventory, so it is preflighted with a
// strict single-pass JSON token walk before the native parser materializes
// values. JSON.parse silently keeps the last duplicate member, which could let
// a second route, document or token-profile entry shadow the one the verifier
// inspects. The preflight reports only the file and the JSON Pointer of the
// conflicting member, never the parsed payload, and runs before topology
// validation so a duplicate or syntax error cannot be masked by a later check.
function parseTopologyJson(text) {
  const invalid = () => assert.fail("edge-topology.json: invalid JSON");
  const pointerSegment = (segment) => String(segment).replaceAll("~", "~0").replaceAll("/", "~1");
  let firstDuplicatePointer;
  let index = 0;

  const skipWhitespace = () => {
    while (index < text.length) {
      const code = text.charCodeAt(index);
      if (code === 0x20 || code === 0x09 || code === 0x0a || code === 0x0d) index++;
      else break;
    }
  };

  const parseStringToken = () => {
    if (text[index] !== '"') invalid();
    const start = index;
    index++;
    while (index < text.length) {
      const code = text.charCodeAt(index);
      if (code === 0x22) {
        index++;
        try {
          return JSON.parse(text.slice(start, index));
        } catch {
          invalid();
        }
      }
      if (code === 0x5c) {
        const escaped = text[index + 1];
        if (escaped === "u") {
          if (!/^[0-9a-fA-F]{4}$/u.test(text.slice(index + 2, index + 6))) invalid();
          index += 6;
          continue;
        }
        if (escaped !== undefined && '"\\/bfnrt'.includes(escaped)) {
          index += 2;
          continue;
        }
        invalid();
      }
      if (code < 0x20) invalid();
      index++;
    }
    invalid();
  };

  const parseLiteral = (literal) => {
    if (text.slice(index, index + literal.length) !== literal) invalid();
    index += literal.length;
  };

  const parseNumber = () => {
    const match = /^-?(?:0|[1-9]\d*)(?:\.\d+)?(?:[eE][+-]?\d+)?/u.exec(text.slice(index));
    if (!match) invalid();
    index += match[0].length;
  };

  const parseObject = (pointer) => {
    index++;
    const members = new Set();
    skipWhitespace();
    if (text[index] === "}") {
      index++;
      return;
    }
    for (;;) {
      skipWhitespace();
      const name = parseStringToken();
      const memberPointer = `${pointer}/${pointerSegment(name)}`;
      if (members.has(name) && firstDuplicatePointer === undefined)
        firstDuplicatePointer = memberPointer;
      members.add(name);
      skipWhitespace();
      if (text[index] !== ":") invalid();
      index++;
      parseValue(memberPointer);
      skipWhitespace();
      if (text[index] === ",") {
        index++;
        continue;
      }
      if (text[index] === "}") {
        index++;
        return;
      }
      invalid();
    }
  };

  const parseArray = (pointer) => {
    index++;
    skipWhitespace();
    if (text[index] === "]") {
      index++;
      return;
    }
    for (let item = 0; ; item += 1) {
      parseValue(`${pointer}/${item}`);
      skipWhitespace();
      if (text[index] === ",") {
        index++;
        continue;
      }
      if (text[index] === "]") {
        index++;
        return;
      }
      invalid();
    }
  };

  const parseValue = (pointer) => {
    skipWhitespace();
    const char = text[index];
    if (char === "{") return parseObject(pointer);
    if (char === "[") return parseArray(pointer);
    if (char === '"') {
      parseStringToken();
      return;
    }
    if (char === "t") return parseLiteral("true");
    if (char === "f") return parseLiteral("false");
    if (char === "n") return parseLiteral("null");
    if (char === "-" || (char >= "0" && char <= "9")) return parseNumber();
    invalid();
  };

  parseValue("");
  skipWhitespace();
  if (index !== text.length) invalid();
  let value;
  try {
    value = JSON.parse(text);
  } catch (error) {
    if (error instanceof SyntaxError) invalid();
    throw error;
  }
  if (firstDuplicatePointer !== undefined)
    assert.fail(`edge-topology.json: duplicate member at ${firstDuplicatePointer}`);
  return value;
}

export function verifyCommerceContract({
  root,
  internalRoot = path.resolve(root, "grpc/v2"),
  structureDigests = FROZEN_OPENAPI_STRUCTURE_DIGESTS,
} = {}) {
  const http = path.join(root, "http/v1");
  const grpc = path.join(root, "grpc/v1");
  const examples = path.join(root, "examples/v1");
  const customer = parse(fs.readFileSync(path.join(http, "customer.openapi.yaml"), "utf8"));
  const admin = parse(fs.readFileSync(path.join(http, "admin.openapi.yaml"), "utf8"));
  const licenseDesired = JSON.parse(
    fs.readFileSync(path.join(root, "events/v1/license-desired.schema.json"), "utf8"),
  );
  const licenseState = JSON.parse(
    fs.readFileSync(path.join(root, "events/v1/license-state.schema.json"), "utf8"),
  );

  function readJson(file) {
    return JSON.parse(fs.readFileSync(path.join(examples, file), "utf8"));
  }

  // Edge topology is read up front so the frozen operation inventory can be
  // checked independently of the documents under test.
  const topology = parseTopologyJson(
    fs.readFileSync(path.join(http, "edge-topology.json"), "utf8"),
  );

  // The allowlist inventory is fixed before any document is inspected, so a
  // missing, duplicated or extra operation entry reports itself first.
  assertFrozenOperationErrorInventory();
  assertFrozenSuccessInventory();

  // Document-level structure and authentication. This runs before the example
  // mounts so a mutated operation surface reports its own invariant first.
  for (const [name, document] of [
    ["customer", customer],
    ["admin", admin],
  ]) {
    assert.equal(document.openapi, "3.1.0", `${name} OpenAPI must use 3.1.0`);
    assert.equal(document.info.version, "1.0.0", `${name} contract must be versioned 1.0.0`);
    assertNoWebhooks(document, name);
    assertLocalReferenceBoundary(document, name);
    assertFrozenEdgeOrigin(document, name);
    const operations = operationsOf(document, name);
    const operationIds = operations.map(({ operation }) => operation.operationId);
    assert.equal(
      new Set(operationIds).size,
      operationIds.length,
      `${name} operationIds are unique`,
    );
    assertBearerAuthScheme(document, name);
    for (const { method, route, operation } of operations) {
      const operationLabel = `${name} operation ${operation.operationId} (${method.toUpperCase()} ${route})`;
      assert.notEqual(method, "delete", `${name} forbids delete on ${route}`);
      assert.doesNotMatch(route, /\/(delete|purge|provision|deprovision)(\/|$)/i);
      assert.ok(operation.responses, `${operation.operationId} must define responses`);
      assert.ok(
        operation["x-required-permission"],
        `${operation.operationId} must define a required permission`,
      );
      assert.ok(Array.isArray(operation.tags) && operation.tags.length > 0);
      if (Object.hasOwn(operation, "security")) {
        assert.deepEqual(
          operation.security,
          [{ bearerAuth: [] }],
          `${operationLabel} must, when it declares an explicit security override, require exactly one bearerAuth entry with an empty scopes array and no second scheme; found ${JSON.stringify(operation.security)}`,
        );
      } else {
        assert.deepEqual(
          document.security,
          [{ bearerAuth: [] }],
          `${operationLabel} declares no security override, so the document-level security must require exactly one bearerAuth entry with an empty scopes array and no second scheme; found ${JSON.stringify(document.security)}`,
        );
      }
      assertOperationErrorAllowlist(operationLabel, operation.operationId, operation);
      assertNoOperationCallbacks(operationLabel, operation);
      assertFrozenSuccessResponse(document, operationLabel, operation.operationId, operation);
      const frozenStatuses = FROZEN_RESPONSE_STATUSES.get(
        `${name} ${method.toUpperCase()} ${route} ${operation.operationId}`,
      );
      if (frozenStatuses) {
        const observed = Object.keys(operation.responses).sort();
        const expected = [...frozenStatuses].sort();
        const missing = expected.filter((status) => !observed.includes(status));
        const unexpected = observed.filter((status) => !expected.includes(status));
        assert.deepEqual(
          observed,
          expected,
          `${operationLabel} responses must be exactly ${JSON.stringify(expected)}; missing ${JSON.stringify(missing)}, unexpected ${JSON.stringify(unexpected)}`,
        );
      }
    }
    const serialized = JSON.stringify(document.paths);
    assert.doesNotMatch(
      serialized,
      /mark-?paid|force-?paid|force-?ready|manual-?ready|provision-?evidence/i,
      `${name} exposes no payment or readiness override`,
    );
  }

  // Frozen public operation inventory: each document must expose exactly the
  // frozen operations for its edge, so renaming or removing an operation in both
  // the document and the topology cannot pass.
  assert.equal(
    FROZEN_OPERATION_KEYS.size,
    FROZEN_PUBLIC_OPERATIONS.length,
    "frozen public operation inventory must not repeat an operation",
  );
  for (const [edge, document] of [
    ["customer", customer],
    ["admin", admin],
  ]) {
    const frozen = new Map(
      FROZEN_PUBLIC_OPERATIONS.filter(([candidateEdge]) => candidateEdge === edge).map(
        (operation) => [frozenOperationKey(operation), operation[3]],
      ),
    );
    const observed = new Map(
      operationsOf(document).map(({ method, route, operation }) => [
        `${edge} ${method.toUpperCase()} ${route} ${operation.operationId}`,
        operation.operationId,
      ]),
    );
    for (const [key, operationId] of frozen)
      assert.ok(
        observed.has(key),
        `frozen public operation inventory: ${edge} OpenAPI is missing the frozen operation ${key} (${operationId})`,
      );
    for (const [key, operationId] of observed)
      assert.ok(
        frozen.has(key),
        `frozen public operation inventory: ${edge} OpenAPI exposes operation ${operationId} at ${key}, which is not a frozen public operation`,
      );
    assert.equal(
      observed.size,
      frozen.size,
      `frozen public operation inventory: ${edge} OpenAPI must expose exactly ${frozen.size} operations; found ${observed.size}`,
    );
  }

  // OpenAPI structure and authority.
  const requiredResponseExamples = [
    [customer, "getCommerceCatalog", "200", { catalog: "Catalog" }, "CatalogResponse"],
    [
      customer,
      "getCommerceBasket",
      "200",
      {
        empty: "EmptyBasket",
        cleared: "ClearedBasket",
        dedicatedWithAddOn: "DedicatedBasket",
      },
      "Basket",
    ],
    [customer, "putCommerceBasket", "200", { dedicatedWithAddOn: "DedicatedBasket" }, "Basket"],
    [
      customer,
      "createCommerceOrder",
      "201",
      {
        shared: "CreatedSharedCheckout",
        dedicated: "CreatedDedicatedCheckout",
        pending: "CreatedCheckoutPending",
        paidReplay: "PaidCheckoutReplay",
      },
      "CreateOrderResponse",
    ],
    [customer, "listCommerceOrders", "200", { orders: "OrdersPage" }, "OrderPage"],
    [
      customer,
      "getCommerceOrder",
      "200",
      {
        sharedActive: "SharedActiveOrder",
        dedicatedActive: "DedicatedActiveOrder",
        pendingPayment: "PaymentPendingOrder",
        readinessFailed: "ReadinessFailedOrder",
        rejected: "RejectedOrder",
      },
      "CustomerOrder",
    ],
    [admin, "listAdminCommerceOrders", "200", { orders: "AdminOrdersPage" }, "AdminOrderPage"],
    [
      admin,
      "getAdminCommerceOrder",
      "200",
      {
        approved: "AdminOrderApproved",
        ready: "AdminOrderReady",
        sharedReady: "AdminOrderSharedReady",
        approvalPending: "AdminOrderApprovalPending",
        failed: "AdminOrderFailed",
        grantPending: "AdminOrderGrantPending",
        probeRetrying: "AdminOrderProbeRetrying",
        rejected: "AdminOrderRejected",
      },
      "AdminOrder",
    ],
    [admin, "decideAdminCommerceOrder", "200", { approved: "AdminOrderApproved" }, "AdminOrder"],
    [
      admin,
      "recordAdminPlacementEvidence",
      "200",
      { verifying: "AdminOrderVerifying" },
      "AdminOrder",
    ],
  ];
  const mountedResponses = [];
  for (const [document, operationId, status, slots, schemaName] of requiredResponseExamples) {
    const match = operationsOf(document).find(
      ({ operation }) => operation.operationId === operationId,
    );
    const media = match?.operation.responses?.[status]?.content?.["application/json"];
    for (const [slot, component] of Object.entries(slots))
      assert.equal(
        media?.examples?.[slot]?.$ref,
        `#/components/examples/${component}`,
        `${operationId} ${status} application/json ${slot} must reference ${component}`,
      );
    mountedResponses.push({
      document,
      operation: match?.operation,
      operationId,
      status,
      media,
      slots,
      schemaName,
    });
  }

  // Mounted Problem responses are validated after the success example mounts so
  // a misplaced success example keeps its own actionable diagnostic. This pass
  // resolves each component response and compares the advertised code set with
  // the per-operation allowlist, which catches a same-status component swap that
  // changes the advertised codes without changing the response status keys.
  for (const [name, document] of [
    ["customer", customer],
    ["admin", admin],
  ]) {
    for (const { method, route, operation } of operationsOf(document, name)) {
      const operationLabel = `${name} operation ${operation.operationId} (${method.toUpperCase()} ${route})`;
      assertMountedProblemResponses(document, operationLabel, operation.operationId, operation);
    }
  }

  const customerRoutes = [
    "get /v1/commerce/catalog",
    "get /v1/commerce/basket",
    "put /v1/commerce/basket",
    "get /v1/commerce/orders",
    "post /v1/commerce/orders",
    "get /v1/commerce/orders/{orderId}",
  ];
  for (const entry of customerRoutes) {
    const [method, route] = entry.split(" ");
    assert.ok(customer.paths[route]?.[method], `missing customer operation ${entry}`);
  }
  for (const { operation } of operationsOf(customer))
    assert.equal(operation["x-required-permission"], "commerce.customer");
  for (const { operation } of operationsOf(customer)) {
    assert.equal(
      operation.responses["403"]?.$ref,
      "#/components/responses/Forbidden",
      `${operation.operationId} must declare the reachable 403 permission failure`,
    );
    assert.equal(
      operation.responses["401"]?.$ref,
      "#/components/responses/Unauthenticated",
      `${operation.operationId} must declare 401`,
    );
  }
  assert.equal(
    customer.paths["/v1/commerce/orders/{orderId}"].get.responses["400"]?.$ref,
    "#/components/responses/ValidationProblem",
    "customer order detail must declare 400 for a malformed orderId",
  );
  for (const operationId of ["listCommerceOrders", "createCommerceOrder", "getCommerceOrder"])
    assert.equal(
      operationsOf(customer).find(({ operation }) => operation.operationId === operationId)
        ?.operation.responses?.["404"]?.$ref,
      "#/components/responses/NotFound",
      `${operationId} declares the scoped 404 on a missing reread`,
    );
  for (const operationId of ["listCommerceOrders", "createCommerceOrder", "getCommerceOrder"]) {
    const operation = operationsOf(customer).find(
      ({ operation: candidate }) => candidate.operationId === operationId,
    )?.operation;
    assert.ok(operation, `customer operation ${operationId} exists`);
    assert.equal(
      operation.responses["503"]?.$ref,
      "#/components/responses/Unavailable",
      `${operationId} declares dependency 503`,
    );
    if (operationId !== "getCommerceOrder")
      assert.equal(
        operation.responses["404"]?.$ref,
        "#/components/responses/NotFound",
        `${operationId} declares scoped 404`,
      );
  }

  const adminPermissions = new Map([
    ["listAdminCommerceOrders", "CommerceOrdersRead"],
    ["getAdminCommerceOrder", "CommerceOrdersRead"],
    ["decideAdminCommerceOrder", "CommerceOrdersDecide"],
    ["recordAdminPlacementEvidence", "CommercePlacementRecord"],
  ]);
  const adminOperations = operationsOf(admin);
  assert.equal(
    adminOperations.length,
    adminPermissions.size,
    "admin exposes exactly four operations",
  );
  for (const { route, operation } of adminOperations) {
    assert.equal(
      operation["x-required-permission"],
      adminPermissions.get(operation.operationId),
      `${operation.operationId} permission`,
    );
    assert.match(
      route,
      /^\/v1\/admin\/commerce\/tenants\/\{tenantId\}\/orders/,
      "admin route scope",
    );
  }
  for (const { operation } of adminOperations) {
    const names = (operation.parameters ?? []).map((parameter) =>
      parameter.$ref ? parameter.$ref.split("/").at(-1) : parameter.name,
    );
    assert.ok(names.includes("TenantId"), `${operation.operationId} requires a tenant parameter`);
  }

  const adminMutationRoutes = [
    [
      "decideAdminCommerceOrder",
      "decision",
      "DecisionRequest",
      "DecideOrder",
      "DecideOrderRequest",
      [
        ["Decision", "decision"],
        ["string", "reason"],
      ],
    ],
    [
      "recordAdminPlacementEvidence",
      "placement-evidence",
      "PlacementEvidenceRequest",
      "RecordPlacementEvidence",
      "RecordPlacementEvidenceRequest",
      [
        ["string", "placement_id"],
        ["string", "evidence_reference"],
      ],
    ],
  ];
  for (const [operationId, action, bodySchema] of adminMutationRoutes) {
    const route = `/v1/admin/commerce/tenants/{tenantId}/orders/{orderId}/${action}`;
    const operation = admin.paths[route]?.post;
    assert.equal(
      operation?.operationId,
      operationId,
      `${operationId} targets the tenant and order route`,
    );
    for (const [parameter, name] of [
      ["TenantId", "tenantId"],
      ["OrderId", "orderId"],
    ]) {
      const ref = `#/components/parameters/${parameter}`;
      const label = `${operationId} requires the ${name} UUID path parameter`;
      assert.ok(
        operation.parameters?.some((p) => p.$ref === ref),
        label,
      );
      const definition = admin.components.parameters[parameter];
      assert.equal(definition?.name, name, label);
      assert.equal(definition?.in, "path", label);
      assert.equal(definition?.required, true, label);
      const schema =
        definition.schema?.$ref === "#/components/schemas/TenantId"
          ? admin.components.schemas.TenantId
          : definition.schema;
      assert.equal(schema?.format, "uuid", label);
    }
    assert.equal(
      operation.requestBody?.content?.["application/json"]?.schema?.$ref,
      `#/components/schemas/${bodySchema}`,
      `${operationId} preserves its HTTP mutation body`,
    );
    const properties = admin.components.schemas[bodySchema].properties;
    for (const name of ["tenantId", "orderId", "actorId"])
      assert.ok(!Object.hasOwn(properties, name), `${bodySchema} does not accept ${name}`);
  }

  // Schema shape and no cross-plane leakage.
  const customerSchemas = customer.components.schemas;
  const adminSchemas = admin.components.schemas;
  const customerOrder = customerSchemas.CustomerOrder;
  assert.deepEqual(customerOrder.required, [
    "orderId",
    "subscriptionId",
    "tier",
    "addOnCodes",
    "total",
    "status",
    "revision",
    "createdAt",
    "updatedAt",
    "license",
  ]);
  assert.deepEqual(customerSchemas.OrderStatus.enum, ORDER_STATUSES);
  assert.deepEqual(customerSchemas.Tier.enum, ["shared", "dedicated"]);
  assert.deepEqual(customerSchemas.Money.properties.amountMinor.maximum, SAFE_INTEGER);
  assert.equal(customerSchemas.Money.properties.amountMinor.minimum, 1);
  assert.equal(customerSchemas.Money.properties.currency.pattern, "^[A-Z]{3}$");
  assert.equal(customerSchemas.Revision.maximum, MAX_UINT32);
  assert.equal(
    "desiredRevision" in customerOrder.properties,
    false,
    "CustomerOrder hides desiredRevision",
  );
  assert.equal(customerSchemas.BasketRevision.minimum, 0);
  assert.equal(customerSchemas.BasketRevision.maximum, MAX_UINT32);
  assert.equal(customerSchemas.PutBasketRequest.additionalProperties, false);
  assert.equal(customerSchemas.CreateOrderRequest.additionalProperties, false);
  assert.equal(
    customerSchemas.PutBasketRequest.properties.expectedRevision.$ref.split("/").at(-1),
    "BasketRevision",
  );

  const customerProperties = collectPropertyNames(customerSchemas);
  for (const forbidden of [
    "payment",
    "approval",
    "fulfillment",
    "audit",
    "paidThrough",
    "actorId",
    "evidenceReference",
    "failureCode",
  ])
    assert.equal(
      customerProperties.has(forbidden),
      false,
      `customer contract must not expose staff-only property ${forbidden}`,
    );

  const adminOrder = adminSchemas.AdminOrder;
  for (const required of [
    "orderId",
    "subscriptionId",
    "tier",
    "addOnCodes",
    "total",
    "status",
    "revision",
    "createdAt",
    "updatedAt",
    "payment",
    "approval",
    "fulfillment",
    "audit",
  ])
    assert.ok(adminOrder.required.includes(required), `AdminOrder requires ${required}`);
  assert.equal("license" in adminOrder.properties, false, "AdminOrder omits the license");
  assert.equal(
    "desiredRevision" in adminOrder.properties,
    false,
    "AdminOrder hides desiredRevision",
  );
  assert.deepEqual(adminSchemas.Payment.required, ["status", "paidThrough"]);
  assert.deepEqual(adminSchemas.Payment.properties.status.enum, ["pending", "paid"]);
  assert.deepEqual(adminSchemas.Approval.properties.status.enum, [
    "pending",
    "approved",
    "rejected",
  ]);
  assert.deepEqual(adminSchemas.Fulfillment.properties.status.enum, [
    "awaitingEvidence",
    "verifying",
    "ready",
    "failed",
  ]);
  assert.deepEqual(adminSchemas.Fulfillment.properties.failureCode.oneOf[0].enum, [
    "binding_mismatch",
    "capability_unavailable",
    "probe_unavailable",
  ]);
  assert.deepEqual(adminSchemas.AuditEntry.properties.action.enum, [
    "approve",
    "reject",
    "recordPlacementEvidence",
  ]);
  assert.equal(adminSchemas.DecisionRequest.additionalProperties, false);
  assert.equal(adminSchemas.PlacementEvidenceRequest.additionalProperties, false);
  assert.equal(adminSchemas.DecisionRequest.properties.reason.maxLength, 512);
  assert.equal(adminSchemas.PlacementEvidenceRequest.properties.evidenceReference.maxLength, 512);
  const adminProperties = collectPropertyNames(adminSchemas);
  for (const forbidden of ["license", "checkoutUrl", "secretReference", "connectionString"])
    assert.equal(
      adminProperties.has(forbidden),
      false,
      `admin contract must not expose ${forbidden}`,
    );

  const requestSchemas = {
    customer: ["PutBasketRequest", "CreateOrderRequest"],
    admin: ["DecisionRequest", "PlacementEvidenceRequest"],
  };
  for (const [plane, names] of Object.entries(requestSchemas)) {
    const document = plane === "customer" ? customer : admin;
    for (const name of names) {
      const schema = document.components.schemas[name];
      for (const forbidden of ["tenantId", "tenantSlug", "actorId", "price", "total", "status"])
        assert.equal(forbidden in schema.properties, false, `${name} must not accept ${forbidden}`);
      assert.equal(schema.additionalProperties, false, `${name} rejects unknown properties`);
    }
  }
  const createOrderProbe = schemaErrors(
    customerSchemas.CreateOrderRequest,
    {
      basketRevision: 1,
      tenantId: "3f0f0f6e-6b1a-4d1e-9f4a-1c2b3d4e5f60",
    },
    "$",
    new Set(),
    customer,
  );
  assert.ok(createOrderProbe.length > 0, "customer order requests must reject tenant scope input");
  const decisionProbe = schemaErrors(
    adminSchemas.PlacementEvidenceRequest,
    {
      placementId: "5d6e7f80-91a2-4c3d-9e4f-506172839405",
      evidenceReference: "evidence://ops/check",
      expectedRevision: 3,
      ready: true,
    },
    "$",
    new Set(),
    admin,
  );
  assert.ok(decisionProbe.length > 0, "staff requests cannot supply a ready flag");

  // Problem contract and error-class fixtures.
  for (const [name, document] of [
    ["customer", customer],
    ["admin", admin],
  ]) {
    const problem = document.components.schemas.Problem;
    assert.deepEqual(new Set(problem.properties.code.enum), new Set(PROBLEM_CODES.keys()));
    assert.deepEqual(
      new Set(problem.properties.status.enum),
      new Set([...PROBLEM_CODES.values()]),
      `${name} problem statuses`,
    );
    assert.deepEqual(problem.required, ["type", "title", "status", "code"]);
  }
  const problemFixture = readJson("example-problems.json");
  assert.equal(problemFixture.kind, "problemCatalog");
  assert.equal(problemFixture.examples.length, PROBLEM_CODES.size, "one fixture per error class");
  for (const problem of problemFixture.examples) {
    assertMatches(customer, customerSchemas.Problem, problem, "problem fixture");
    assert.equal(problem.status, PROBLEM_CODES.get(problem.code), `${problem.code} status mapping`);
    assert.doesNotMatch(problem.detail ?? "", /[\r\n]|Exception|\bat [A-Z][\w.]+\b/);
  }
  assert.deepEqual(
    new Set(problemFixture.examples.map(({ code }) => code)),
    new Set(PROBLEM_CODES.keys()),
  );

  // Pagination and idempotency parameters.
  for (const [name, document] of [
    ["customer", customer],
    ["admin", admin],
  ]) {
    const limit = document.components.parameters.Limit.schema;
    assert.equal(limit.default, 25, `${name} default limit`);
    assert.equal(limit.maximum, 100, `${name} maximum limit`);
    assert.equal(limit.minimum, 1);
    assert.equal(document.components.parameters.Cursor.schema.minLength, 1);
  }
  const idempotencyKey = customer.components.parameters.IdempotencyKey;
  assert.equal(idempotencyKey.required, true);
  assert.equal(idempotencyKey.name, "Idempotency-Key");
  assert.match(idempotencyKey.schema.$ref, /IdempotencyKey$/u);
  assert.equal(customerSchemas.IdempotencyKey.format, "uuid");

  // OpenAPI examples are typed and file-backed fixtures agree with them.
  const customerExampleSchemas = {
    Catalog: "CatalogResponse",
    EmptyBasket: "Basket",
    ClearedBasket: "Basket",
    DedicatedBasket: "Basket",
    PutDedicatedBasket: "PutBasketRequest",
    CreateSharedOrder: "CreateOrderRequest",
    OrdersPage: "OrderPage",
    CreatedSharedCheckout: "CreateOrderResponse",
    CreatedDedicatedCheckout: "CreateOrderResponse",
    CreatedCheckoutPending: "CreateOrderResponse",
    PaidCheckoutReplay: "CreateOrderResponse",
    GrantPendingOrder: "CustomerOrder",
    RetryPendingOrder: "CustomerOrder",
    PendingApprovalOrder: "CustomerOrder",
    ApprovalOnlyOrder: "CustomerOrder",
    SharedActiveOrder: "CustomerOrder",
    DedicatedActiveOrder: "CustomerOrder",
    PaymentPendingOrder: "CustomerOrder",
    ReadinessFailedOrder: "CustomerOrder",
    RejectedOrder: "CustomerOrder",
    InvalidRequestProblem: "Problem",
    UnauthenticatedProblem: "Problem",
    ForbiddenProblem: "Problem",
    NotFoundProblem: "Problem",
    StaleRevisionProblem: "Problem",
    IdempotencyConflictProblem: "Problem",
    InvalidTransitionProblem: "Problem",
    UnsupportedOptionProblem: "Problem",
    UnavailableProblem: "Problem",
  };
  const adminExampleSchemas = {
    AdminOrdersPage: "AdminOrderPage",
    AdminOrderApproved: "AdminOrder",
    AdminOrderGrantPending: "AdminOrder",
    AdminOrderProbeRetrying: "AdminOrder",
    AdminOrderRejected: "AdminOrder",
    AdminOrderVerifying: "AdminOrder",
    AdminOrderReady: "AdminOrder",
    AdminOrderSharedReady: "AdminOrder",
    AdminOrderApprovalPending: "AdminOrder",
    AdminOrderFailed: "AdminOrder",
    ApproveDecision: "DecisionRequest",
    RejectDecision: "DecisionRequest",
    RecordPlacementEvidence: "PlacementEvidenceRequest",
    InvalidRequestProblem: "Problem",
    UnauthenticatedProblem: "Problem",
    ForbiddenProblem: "Problem",
    NotFoundProblem: "Problem",
    StaleRevisionProblem: "Problem",
    InvalidTransitionProblem: "Problem",
    UnavailableProblem: "Problem",
  };
  for (const [name, document, mapping] of [
    ["customer", customer, customerExampleSchemas],
    ["admin", admin, adminExampleSchemas],
  ]) {
    const examples = document.components.examples ?? {};
    assert.deepEqual(
      new Set(Object.keys(examples)),
      new Set(Object.keys(mapping)),
      `${name} OpenAPI examples must have explicit schema mappings`,
    );
  }

  const fixtureExample = new Map([
    ["example-catalog.json", [customer, "Catalog"]],
    ["example-basket-empty.json", [customer, "EmptyBasket"]],
    ["example-basket-cleared.json", [customer, "ClearedBasket"]],
    ["example-basket-dedicated.json", [customer, "DedicatedBasket"]],
    ["example-checkout-created-shared.json", [customer, "CreatedSharedCheckout"]],
    ["example-checkout-pending.json", [customer, "CreatedCheckoutPending"]],
    ["example-checkout-replay-paid.json", [customer, "PaidCheckoutReplay"]],
    ["example-orders-page.json", [customer, "OrdersPage"]],
    ["example-order-payment-pending.json", [customer, "PaymentPendingOrder"]],
    ["example-order-shared-active.json", [customer, "SharedActiveOrder"]],
    ["example-order-dedicated-active.json", [customer, "DedicatedActiveOrder"]],
    ["example-order-grant-pending.json", [customer, "GrantPendingOrder"]],
    ["example-order-probe-retrying.json", [customer, "RetryPendingOrder"]],
    ["example-order-readiness-failed.json", [customer, "ReadinessFailedOrder"]],
    ["example-order-pending-approval.json", [customer, "PendingApprovalOrder"]],
    ["example-order-approval-only.json", [customer, "ApprovalOnlyOrder"]],
    ["example-order-rejected.json", [customer, "RejectedOrder"]],
    ["example-admin-orders-page.json", [admin, "AdminOrdersPage"]],
    ["example-admin-order-approved.json", [admin, "AdminOrderApproved"]],
    ["example-admin-order-verifying.json", [admin, "AdminOrderVerifying"]],
    ["example-admin-order-ready.json", [admin, "AdminOrderReady"]],
    ["example-admin-order-shared-ready.json", [admin, "AdminOrderSharedReady"]],
    ["example-admin-order-grant-pending.json", [admin, "AdminOrderGrantPending"]],
    ["example-admin-order-probe-retrying.json", [admin, "AdminOrderProbeRetrying"]],
    ["example-admin-order-approval-pending.json", [admin, "AdminOrderApprovalPending"]],
    ["example-admin-order-failed.json", [admin, "AdminOrderFailed"]],
    ["example-admin-order-rejected.json", [admin, "AdminOrderRejected"]],
    ["example-admin-decision-approve.json", [admin, "ApproveDecision"]],
    ["example-admin-decision-reject.json", [admin, "RejectDecision"]],
    ["example-admin-placement-evidence.json", [admin, "RecordPlacementEvidence"]],
  ]);
  const fixtureFiles = fs
    .readdirSync(examples)
    .filter((file) => file.endsWith(".json") && file.startsWith("example-"));
  assert.deepEqual(
    new Set(fixtureExample.keys()).size,
    fixtureExample.size,
    "file-backed fixture mappings are unique",
  );
  for (const [file, fixture] of fixtureFiles.map((file) => [file, readJson(file)])) {
    if (
      ["customerOrder", "orderPage", "checkoutCreated", "adminOrder", "adminOrderPage"].includes(
        fixture.kind,
      )
    )
      assert.ok(fixtureExample.has(file), `${file} has an explicit OpenAPI example mapping`);
  }
  const requiredFixtures = [
    "example-catalog.json",
    "example-basket-empty.json",
    "example-basket-cleared.json",
    "example-basket-dedicated.json",
    "example-checkout-created-shared.json",
    "example-checkout-pending.json",
    "example-orders-page.json",
    "example-order-payment-pending.json",
    "example-order-approval-only.json",
    "example-order-shared-active.json",
    "example-order-dedicated-active.json",
    "example-order-grant-pending.json",
    "example-order-probe-retrying.json",
    "example-checkout-replay-paid.json",
    "example-order-readiness-failed.json",
    "example-order-pending-approval.json",
    "example-order-rejected.json",
    "example-admin-orders-page.json",
    "example-admin-order-approved.json",
    "example-admin-order-verifying.json",
    "example-admin-order-ready.json",
    "example-admin-order-shared-ready.json",
    "example-admin-order-grant-pending.json",
    "example-admin-order-probe-retrying.json",
    "example-admin-order-approval-pending.json",
    "example-admin-order-failed.json",
    "example-admin-order-rejected.json",
    "example-admin-decision-approve.json",
    "example-admin-decision-reject.json",
    "example-admin-placement-evidence.json",
    "example-problems.json",
    "example-license-desired.json",
    "example-license-state-active.json",
    "example-license-state-inactive.json",
    "example-license-verification.json",
    "example-license-verification-shared.json",
  ];
  for (const file of requiredFixtures)
    assert.ok(fixtureFiles.includes(file), `missing required fixture ${file}`);
  for (const file of fixtureFiles.filter((name) =>
    [
      "customerOrder",
      "orderPage",
      "checkoutCreated",
      "adminOrder",
      "adminOrderPage",
      "decisionRequest",
      "placementEvidenceRequest",
    ].includes(readJson(name).kind),
  ))
    assert.ok(fixtureExample.has(file), `${file} has an explicit OpenAPI example mapping`);

  const catalogFixture = readJson("example-catalog.json");
  assert.equal(catalogFixture.kind, "catalog");
  const offers = catalogFixture.response.offers;
  assert.equal(offers.length, 2, "catalog fixture has shared and dedicated offers");
  const priceFor = (tier, addOnCodes) => {
    const offer = offers.find((candidate) => candidate.tier === tier);
    assert.ok(offer, `offer for tier ${tier}`);
    let amount = offer.basePrice.amountMinor;
    for (const code of addOnCodes) {
      const addOn = offer.addOns.find((candidate) => candidate.code === code);
      assert.ok(addOn, `add-on ${code} is offered for ${tier}`);
      amount += addOn.price.amountMinor;
    }
    return { amountMinor: amount, currency: offer.basePrice.currency };
  };
  assert.deepEqual(
    priceFor("shared", []),
    { amountMinor: 1000, currency: "USD" },
    "shared fixture price",
  );
  assert.deepEqual(
    priceFor("dedicated", ["replicaReadAccess"]),
    { amountMinor: 3500, currency: "USD" },
    "dedicated plus add-on fixture price",
  );
  assert.deepEqual(
    priceFor("dedicated", []),
    { amountMinor: 3000, currency: "USD" },
    "dedicated fixture price",
  );

  const customerSnapshots = [];
  const adminSnapshots = [];
  const initialCheckoutSnapshots = [];
  const checkoutResponses = [];

  function validateCustomerOrder(order, label) {
    assertProjection(order, CUSTOMER_FORBIDDEN, label);
    assert.ok(
      ORDER_STATUSES.includes(order.status),
      `${label} status must be one of ${ORDER_STATUSES.join(", ")}`,
    );
    assert.deepEqual(order.total, priceFor(order.tier, order.addOnCodes), `${label} order total`);
    if (order.status === "active") {
      assert.notEqual(order.license, null, `${label} active license`);
      const expiresAt = Date.parse(order.license.expiresAt);
      assert.ok(Number.isFinite(expiresAt), `${label} license expiry is valid`);
      assert.ok(expiresAt > Date.parse(order.updatedAt), `${label} active license is unexpired`);
    } else assert.equal(order.license, null, `${label} nonactive license`);
  }

  function validateAdminOrder(order, label) {
    assertProjection(order, ADMIN_FORBIDDEN, label);
    assert.ok(
      ORDER_STATUSES.includes(order.status),
      `${label} status must be one of ${ORDER_STATUSES.join(", ")}`,
    );
    assert.deepEqual(order.total, priceFor(order.tier, order.addOnCodes), `${label} order total`);
    const updatedAt = Date.parse(order.updatedAt);
    assert.ok(Number.isFinite(updatedAt), `${label} updatedAt is valid`);
    const payment = order.payment;
    if (payment.status === "pending")
      assert.equal(payment.paidThrough, null, `${label} pending payment has no period`);
    if (payment.status === "paid") {
      assert.notEqual(payment.paidThrough, null, `${label} paid period exists`);
      assert.ok(Date.parse(payment.paidThrough) > updatedAt, `${label} paid period is current`);
    }
    const approval = order.approval;
    if (approval.status === "pending")
      assert.deepEqual(
        [approval.actorId, approval.reason, approval.occurredAt],
        [null, null, null],
        `${label} pending approval is empty`,
      );
    else {
      assert.notEqual(approval.actorId, null, `${label} decided actor`);
      assert.notEqual(approval.reason, null, `${label} decision reason`);
      assert.notEqual(approval.occurredAt, null, `${label} decision time`);
    }
    const fulfillment = order.fulfillment;
    if (fulfillment.status === "awaitingEvidence")
      assert.deepEqual(
        [
          fulfillment.placementId,
          fulfillment.evidenceReference,
          fulfillment.observedAt,
          fulfillment.failureCode,
        ],
        [null, null, null, null],
        `${label} awaiting evidence is empty`,
      );
    if (fulfillment.status === "verifying") {
      assert.notEqual(fulfillment.placementId, null, `${label} verifying placement`);
      assert.notEqual(fulfillment.evidenceReference, null, `${label} verifying evidence`);
      assert.equal(fulfillment.observedAt, null, `${label} verifying has no observation`);
      assert.ok(
        fulfillment.failureCode === null || fulfillment.failureCode === "probe_unavailable",
        `${label} verifying only permits retryable probe failure`,
      );
    }
    if (fulfillment.status === "ready") {
      assert.notEqual(fulfillment.placementId, null, `${label} ready placement`);
      assert.notEqual(fulfillment.evidenceReference, null, `${label} ready evidence`);
      assert.equal(fulfillment.failureCode, null, `${label} ready has no failure`);
      const observedAt = Date.parse(fulfillment.observedAt);
      assert.ok(Number.isFinite(observedAt), `${label} ready proof time is valid`);
      assert.ok(
        observedAt <= updatedAt && updatedAt < observedAt + 15 * 60 * 1000,
        `${label} ready proof is fresh`,
      );
    }
    if (fulfillment.status === "failed") {
      assert.notEqual(fulfillment.placementId, null, `${label} failed placement`);
      assert.notEqual(fulfillment.evidenceReference, null, `${label} failed evidence`);
      assert.ok(
        ["binding_mismatch", "capability_unavailable"].includes(fulfillment.failureCode),
        `${label} terminal fulfillment failure code`,
      );
      assert.ok(Date.parse(fulfillment.observedAt) <= updatedAt, `${label} terminal failure time`);
    }
    if (approval.status === "rejected") {
      assert.equal(order.status, "rejected", `${label} rejection is final`);
      return;
    }
    if (order.status === "rejected") {
      assert.equal(approval.status, "rejected", `${label} rejected order has final decision`);
      return;
    }
    if (order.status === "pendingPayment") {
      assert.equal(payment.status, "pending", `${label} pending payment gate`);
    }
    if (order.status === "pendingApproval") {
      assert.equal(payment.status, "paid", `${label} pending approval gate paid`);
      assert.equal(approval.status, "pending", `${label} pending approval gate decision`);
    }
    if (order.status === "pendingReadiness") {
      assert.equal(payment.status, "paid", `${label} pending readiness gate paid`);
      assert.equal(approval.status, "approved", `${label} pending readiness gate approved`);
      assert.ok(
        ["awaitingEvidence", "verifying", "ready"].includes(fulfillment.status),
        `${label} pending readiness gate proof`,
      );
    }
    if (order.status === "failed") {
      assert.equal(payment.status, "paid", `${label} failed order is paid`);
      assert.equal(approval.status, "approved", `${label} failed order is approved`);
      assert.equal(fulfillment.status, "failed", `${label} failed status has terminal fulfillment`);
    }
    if (order.status === "active") {
      assert.equal(payment.status, "paid", `${label} active gate paid`);
      assert.equal(approval.status, "approved", `${label} active gate approved`);
      assert.equal(fulfillment.status, "ready", `${label} active gate ready`);
    }
  }

  function validateExample(document, schemaName, payload, label) {
    const schema = document.components.schemas[schemaName];
    assert.ok(schema, `${label} schema ${schemaName} exists`);
    assertMatches(document, { $ref: `#/components/schemas/${schemaName}` }, payload, label);
    if (schemaName === "CustomerOrder") {
      validateCustomerOrder(payload, label);
      customerSnapshots.push({ order: payload, label });
    }
    if (schemaName === "AdminOrder") {
      validateAdminOrder(payload, label);
      adminSnapshots.push({ order: payload, label });
    }
    if (schemaName === "DecisionRequest") {
      assert.equal(payload.reason, payload.reason.trim(), `${label} reason is trimmed`);
      assert.ok(payload.reason.length <= 512, `${label} reason length`);
    }
    if (schemaName === "PlacementEvidenceRequest") {
      assert.match(payload.placementId, UUID, `${label} placement UUID`);
      assert.equal(
        payload.evidenceReference,
        payload.evidenceReference.trim(),
        `${label} evidence is trimmed`,
      );
      assert.ok(payload.evidenceReference.length <= 512, `${label} evidence length`);
    }
    if (schemaName === "CreateOrderResponse") {
      assertProjection(payload, CUSTOMER_FORBIDDEN, label);
      checkoutResponses.push({ response: payload, label });
      validateCustomerOrder(payload.order, `${label}.order`);
      customerSnapshots.push({ order: payload.order, label: `${label}.order` });
      if (label === "example-checkout-created-shared.json")
        initialCheckoutSnapshots.push({ order: payload.order, label: `${label}.order` });
      assert.equal(
        payload.checkoutUrl === null || /^https:\/\//u.test(payload.checkoutUrl),
        true,
        `${label} checkout URL is HTTPS or null`,
      );
      if (payload.order.status !== "pendingPayment")
        assert.equal(payload.checkoutUrl, null, `${label} nonpayable checkout URL`);
    }
    if (schemaName === "OrderPage" || schemaName === "AdminOrderPage") {
      const customerPlane = schemaName === "OrderPage";
      const snapshots = customerPlane ? customerSnapshots : adminSnapshots;
      assertProjection(payload, customerPlane ? CUSTOMER_FORBIDDEN : ADMIN_FORBIDDEN, label);
      assert.ok(
        typeof payload.nextCursor === "string" || payload.nextCursor === null,
        `${label} cursor is string or null`,
      );
      const ids = payload.items.map(({ orderId }) => orderId);
      assert.equal(new Set(ids).size, ids.length, `${label} duplicate orderId`);
      let previous;
      for (const [index, order] of payload.items.entries()) {
        const itemLabel = `${label}.items[${index}]`;
        (customerPlane ? validateCustomerOrder : validateAdminOrder)(order, itemLabel);
        const updatedAt = Date.parse(order.updatedAt);
        assert.ok(Number.isFinite(updatedAt), `${itemLabel} updatedAt is valid`);
        if (previous)
          assert.ok(
            previous.updatedAt > updatedAt ||
              (previous.updatedAt === updatedAt && previous.orderId < order.orderId),
            `${itemLabel} page order updatedAt desc, orderId asc`,
          );
        previous = { updatedAt, orderId: order.orderId };
        snapshots.push({ order, label: itemLabel });
      }
    }
  }
  for (const file of fixtureFiles) {
    const fixture = readJson(file);
    const fixtureSchemaName = {
      catalog: "CatalogResponse",
      basket: "Basket",
      checkoutCreated: "CreateOrderResponse",
      customerOrder: "CustomerOrder",
      orderPage: "OrderPage",
      adminOrder: "AdminOrder",
      adminOrderPage: "AdminOrderPage",
      decisionRequest: "DecisionRequest",
      placementEvidenceRequest: "PlacementEvidenceRequest",
    }[fixture.kind];
    if (fixtureSchemaName) {
      const document =
        fixture.kind.startsWith("admin") || fixture.kind.endsWith("Request") ? admin : customer;
      validateExample(document, fixtureSchemaName, fixturePayload(fixture), file);
    }
    switch (fixture.kind) {
      case "catalog":
        for (const offer of fixture.response.offers) {
          assert.ok(offer.basePrice.amountMinor > 0, `${file}.${offer.tier} base price`);
          assert.ok(
            offer.basePrice.amountMinor <= SAFE_INTEGER,
            `${file}.${offer.tier} base price safe integer`,
          );
          for (const addOn of offer.addOns) {
            assert.ok(addOn.price.amountMinor > 0, `${file}.${addOn.code} add-on price`);
            assert.ok(
              addOn.price.amountMinor <= SAFE_INTEGER,
              `${file}.${addOn.code} add-on price safe integer`,
            );
          }
        }
        break;
      case "basket": {
        const { selection, revision, total } = fixture.response;
        if (selection === null) {
          assert.ok(
            Number.isInteger(revision) && revision >= 0 && revision <= MAX_UINT32,
            `${file} basket revision is uint32`,
          );
          if (file === "example-basket-empty.json")
            assert.equal(revision, 0, `${file} untouched revision`);
          else assert.ok(revision >= 1, `${file} cleared basket keeps its positive revision`);
          assert.equal(total, null, `${file} empty basket total`);
        } else {
          assert.ok(
            Number.isInteger(revision) && revision >= 1 && revision <= MAX_UINT32,
            `${file} populated basket revision is uint32`,
          );
          const offer = offers.find((candidate) => candidate.offerId === selection.offerId);
          assert.ok(offer, `${file} selected offer is offered`);
          assert.deepEqual(
            total,
            priceFor(offer.tier, selection.addOnCodes),
            `${file} basket total`,
          );
        }
        break;
      }
      case "checkoutCreated":
        validateExample(customer, "CreateOrderResponse", fixture.response, file);
        break;
      case "customerOrder":
        validateExample(customer, "CustomerOrder", fixture.order, file);
        break;
      case "orderPage":
        validateExample(customer, "OrderPage", fixture.page, file);
        break;
      case "adminOrder":
        validateExample(admin, "AdminOrder", fixture.order, file);
        break;
      case "adminOrderPage":
        validateExample(admin, "AdminOrderPage", fixture.page, file);
        break;
      case "adminDecisionMutationResponse":
      case "adminEvidenceMutationResponse":
        validateExample(admin, "AdminOrder", fixture.order, file);
        break;
      case "decisionRequest": {
        validateExample(admin, "DecisionRequest", fixture.request, file);
        break;
      }
      case "placementEvidenceRequest": {
        validateExample(admin, "PlacementEvidenceRequest", fixture.request, file);
        break;
      }
      case "problemCatalog":
        break;
      case "licenseDesiredEvent":
        assertMatches(licenseDesired, licenseDesired, fixture.event, file);
        assert.equal(fixture.event.revision >= 1, true, `${file} revision`);
        break;
      case "licenseStateEvent": {
        assertMatches(licenseState, licenseState, fixture.event, file);
        assert.equal(
          fixture.event.revision,
          fixture.event.desiredRevision,
          `${file} revision echo`,
        );
        if (fixture.event.state === "active")
          for (const field of ["licenseRevision", "keyId", "expiresAt"])
            assert.notEqual(fixture.event[field], null, `${file} active ${field}`);
        else
          for (const field of ["licenseRevision", "keyId", "expiresAt"])
            assert.equal(fixture.event[field], null, `${file} inactive ${field}`);
        break;
      }
      case "licenseVerification": {
        if (file === "example-license-verification-shared.json") {
          assert.equal(fixture.valid.valid, true, `${file} valid result`);
          assert.equal(fixture.valid.rejection, null, `${file} valid rejection`);
          break;
        }
        const { valid, rejections } = fixture;
        assert.equal(valid.valid, true, `${file} valid result`);
        assert.equal(valid.rejection, null, `${file} valid rejection`);
        const expectedRejections = [
          "expired",
          "invalid_signature",
          "revoked",
          "unknown_key",
          "wrong_binding",
        ];
        for (const [index, item] of rejections.entries())
          assert.ok(
            expectedRejections.includes(item.rejection),
            `${file}.rejections[${index}].rejection has unsupported code ${item.rejection}`,
          );
        assert.deepEqual(rejections.map(({ rejection }) => rejection).sort(), expectedRejections);
        for (const rejection of rejections) {
          assert.equal(rejection.valid, false, `${file} rejection valid flag`);
          assert.equal(rejection.claims, null, `${file} rejection claims`);
        }
        break;
      }
      default:
        assert.fail(`unknown fixture kind ${fixture.kind} in ${file}`);
    }
  }

  for (const [name, document, mapping] of [
    ["customer", customer, customerExampleSchemas],
    ["admin", admin, adminExampleSchemas],
  ]) {
    for (const [exampleName, schemaName] of Object.entries(mapping)) {
      const example = document.components.examples[exampleName];
      assert.ok(example, `${name} OpenAPI example ${exampleName} exists`);
      const exampleLabel = `${name} OpenAPI example ${exampleName}`;
      const mountedAsOrderResponse = ["AdminOrderApproved", "AdminOrderVerifying"].includes(
        exampleName,
      );
      const actualSchema =
        exampleName === "CreateSharedOrder"
          ? "CreateOrderRequest"
          : ["ApproveDecision", "RejectDecision", "RecordPlacementEvidence"].includes(exampleName)
            ? exampleName === "RecordPlacementEvidence"
              ? "PlacementEvidenceRequest"
              : "DecisionRequest"
            : schemaName;
      validateExample(
        document,
        actualSchema,
        example.value,
        mountedAsOrderResponse ? `admin mutation response ${exampleName}` : exampleLabel,
      );
    }
  }

  // Also apply the schema published at each mount, not just the component's semantic mapping.
  for (const {
    document,
    operation,
    operationId,
    status,
    media,
    slots,
    schemaName,
  } of mountedResponses) {
    const label = `${operationId} ${status} application/json response schema`;
    const schema = media.schema;
    assert.ok(
      schema && typeof schema === "object" && !Array.isArray(schema),
      `${label} is missing or invalid`,
    );
    const schemaRef = `#/components/schemas/${schemaName}`;
    assert.equal(schema.$ref, schemaRef, `${label} must reference ${schemaName}`);
    for (const [slot, component] of Object.entries(slots))
      assertCommerceSuccessBody(
        document,
        operation,
        status,
        "application/json",
        document.components.examples[component].value,
        `${label} for ${slot} (${component})`,
      );
  }

  // Check replay intent before lifecycle joins so a foreign replay cannot mask the binding error.
  const paidReplayFixture = readJson("example-checkout-replay-paid.json");
  const firstCreatedOrder = initialCheckoutSnapshots[0]?.order;
  assert.ok(firstCreatedOrder, "shared first-create customer projection exists");
  const paidReplayLabels = [
    "example-checkout-replay-paid.json",
    "customer OpenAPI example PaidCheckoutReplay",
  ];
  for (const label of paidReplayLabels) {
    const response = checkoutResponses.find((entry) => entry.label === label)?.response;
    assert.ok(response, `${label} shared paid replay response exists`);
    assert.equal(
      response.order.orderId,
      firstCreatedOrder.orderId,
      `${label} shared replay order binding`,
    );
    assert.equal(
      response.order.subscriptionId,
      firstCreatedOrder.subscriptionId,
      `${label} shared replay subscription binding`,
    );
    assert.notEqual(
      response.order.status,
      "pendingPayment",
      `${label} shared PaidCheckoutReplay must be paid, not pendingPayment`,
    );
    assert.equal(response.checkoutUrl, null, `${label} shared PaidCheckoutReplay is nonpayable`);
  }

  // Optional fixture-only expectation: pendingReadiness itself says nothing about proof readiness.
  const { expectReadyPlacement } = paidReplayFixture;
  if (expectReadyPlacement !== undefined)
    assert.equal(
      expectReadyPlacement,
      true,
      "paid replay expectReadyPlacement must be true when set",
    );
  const paidReplayOrderLabels = new Set(paidReplayLabels.map((label) => `${label}.order`));

  // Lifecycle cross-checks between customer and admin projections.
  const adminEvidenceFields = {
    payment: ["status", "paidThrough"],
    approval: ["status", "actorId", "reason", "occurredAt"],
    fulfillment: ["status", "placementId", "evidenceReference", "observedAt", "failureCode"],
  };
  function assertAdminEvidenceAgreement(order, reference, label) {
    for (const [field, keys] of Object.entries(adminEvidenceFields))
      for (const key of keys)
        assert.deepEqual(
          order[field][key],
          reference[field][key],
          `${label} same-snapshot ${field} agreement (${key})`,
        );
  }

  for (const { order: customerOrder, label } of customerSnapshots) {
    const active = customerOrder.status === "active";
    const paidReplay = paidReplayOrderLabels.has(label);
    const grantPendingReplay = expectReadyPlacement === true && paidReplay;
    if (grantPendingReplay)
      assert.equal(
        customerOrder.status,
        "pendingReadiness",
        `${label} explicit grant-pending replay status`,
      );
    if (!active && !paidReplay) continue;

    const sameInstantAdmin = adminSnapshots.filter(
      ({ order }) =>
        order.orderId === customerOrder.orderId && order.updatedAt === customerOrder.updatedAt,
    );
    for (const { order, label: adminLabel } of sameInstantAdmin.slice(1))
      assertAdminEvidenceAgreement(order, sameInstantAdmin[0].order, adminLabel);
    const requiresReadyGrant = active || grantPendingReplay;
    const evidence = sameInstantAdmin.find(
      ({ order }) =>
        order.subscriptionId === customerOrder.subscriptionId &&
        order.revision === customerOrder.revision &&
        order.status === customerOrder.status &&
        order.payment.status === "paid" &&
        (!requiresReadyGrant ||
          (order.approval.status === "approved" && order.fulfillment.status === "ready")),
    );
    const requirement = active
      ? "active grant"
      : grantPendingReplay
        ? "ready grant-pending evidence"
        : "paid replay evidence";
    assert.ok(evidence, `${label} requires same-snapshot Admin ${requirement}`);
    const { order } = evidence;
    assert.equal(order.tier, customerOrder.tier, `${label} tier binding`);
    assert.deepEqual(order.addOnCodes, customerOrder.addOnCodes, `${label} add-on binding`);
    assert.deepEqual(order.total, customerOrder.total, `${label} total binding`);
    const observedAt = Date.parse(order.fulfillment.observedAt);
    const updatedAt = Date.parse(customerOrder.updatedAt);
    const paidThrough = Date.parse(order.payment.paidThrough);
    assert.ok(
      order.payment.status === "paid" && paidThrough > updatedAt,
      `${label} current paid period`,
    );
    if (requiresReadyGrant)
      assert.ok(
        observedAt <= updatedAt && updatedAt < observedAt + 15 * 60 * 1000,
        `${label} fresh proof`,
      );
    if (!active) continue;
    const expectedExpiry = Math.min(paidThrough, observedAt + 15 * 60 * 1000);
    assert.equal(
      Date.parse(customerOrder.license.expiresAt),
      expectedExpiry,
      `${label} order license expiry clamp`,
    );
    assert.ok(
      Date.parse(customerOrder.license.expiresAt) > updatedAt,
      `${label} license unexpired`,
    );
  }
  for (const orderId of new Set(adminSnapshots.map(({ order }) => order.orderId))) {
    const customerHistory = customerSnapshots.filter(({ order }) => order.orderId === orderId);
    const adminHistory = adminSnapshots.filter(({ order }) => order.orderId === orderId);
    assert.ok(
      customerHistory.length > 0,
      `${orderId} Admin fixture has a matching customer fixture`,
    );
    const byInstant = new Map();
    for (const [plane, snapshots] of [
      ["customer", customerHistory],
      ["admin", adminHistory],
    ])
      for (const snapshot of snapshots) {
        const { order, label } = snapshot;
        const timestamp = Date.parse(order.updatedAt);
        assert.ok(Number.isFinite(timestamp), `${label} updatedAt is valid`);
        const entry = byInstant.get(timestamp) ?? { orderId, timestamp, customer: [], admin: [] };
        entry[plane].push(snapshot);
        byInstant.set(timestamp, entry);
      }
    const history = [...byInstant.values()].sort((a, b) => a.timestamp - b.timestamp);
    const immutableReference = history[0]?.customer[0]?.order ?? history[0]?.admin[0]?.order;
    assert.ok(immutableReference, `${orderId} has a historical snapshot`);
    for (const { order, label } of [...customerHistory, ...adminHistory])
      for (const field of ["subscriptionId", "tier", "addOnCodes", "total", "createdAt"])
        assert.deepEqual(
          order[field],
          immutableReference[field],
          `${label} immutable ${field} binding`,
        );
    for (let index = 0; index < history.length; index++) {
      const current = history[index];
      assert.ok(
        current.customer.length || current.admin.length,
        `${orderId} snapshot group is nonempty`,
      );
      const records = [...current.customer, ...current.admin];
      const reference = records[0].order;
      for (const { order, label } of records.slice(1)) {
        for (const field of [
          "orderId",
          "subscriptionId",
          "tier",
          "addOnCodes",
          "total",
          "createdAt",
        ])
          assert.deepEqual(order[field], reference[field], `${label} immutable ${field} binding`);
        assert.equal(
          order.updatedAt,
          reference.updatedAt,
          `${label} same-instant updatedAt binding`,
        );
        if (current.customer.length && current.admin.length) {
          assert.equal(order.status, reference.status, `${label} same-instant status`);
          assert.equal(order.revision, reference.revision, `${label} same-instant revision`);
        }
        if ("license" in order && "license" in reference)
          assert.deepEqual(
            order.license,
            reference.license,
            `${label} same-instant license binding`,
          );
        if ("payment" in order && "payment" in reference)
          assertAdminEvidenceAgreement(order, reference, label);
        if ("audit" in order && "audit" in reference)
          assert.deepEqual(order.audit, reference.audit, `${label} same-instant audit binding`);
      }
      for (const plane of ["customer", "admin"])
        for (const { order, label } of current[plane].slice(1)) {
          const baseline = current[plane][0].order;
          for (const field of [
            "orderId",
            "subscriptionId",
            "tier",
            "total",
            "createdAt",
            "updatedAt",
            "status",
            "revision",
          ])
            assert.deepEqual(order[field], baseline[field], `${label} same-plane ${field}`);
          assert.deepEqual(order.addOnCodes, baseline.addOnCodes, `${label} same-plane add-ons`);
        }
      if (index > 0)
        assert.ok(
          reference.revision >
            history[index - 1].customer.concat(history[index - 1].admin)[0].order.revision,
          `${orderId} historical revision increases`,
        );
    }
  }

  const desiredEvent = readJson("example-license-desired.json").event;
  const activeLicenseState = readJson("example-license-state-active.json").event;
  assert.equal(desiredEvent.enabled, true, "active outcome has enabled desired state");
  assert.match(desiredEvent.tenantId, UUID, "desired tenant is a UUID");
  assert.equal(
    desiredEvent.tenantId,
    activeLicenseState.tenantId,
    "desired outcome tenant binding",
  );
  assert.match(activeLicenseState.orderId, UUID, "outcome order is a UUID");
  assert.match(activeLicenseState.subscriptionId, UUID, "outcome subscription is a UUID");
  assert.equal(desiredEvent.orderId, activeLicenseState.orderId, "desired outcome order binding");
  assert.equal(
    desiredEvent.subscriptionId,
    activeLicenseState.subscriptionId,
    "desired outcome subscription binding",
  );
  assert.equal(desiredEvent.revision, activeLicenseState.revision, "desired outcome generation");
  assert.equal(
    activeLicenseState.desiredRevision,
    desiredEvent.revision,
    "desired outcome generation",
  );
  assert.ok(
    Date.parse(activeLicenseState.occurredAt) >= Date.parse(desiredEvent.occurredAt),
    "active outcome follows desired event",
  );
  assert.equal(activeLicenseState.expiresAt, desiredEvent.notAfter, "desired outcome expiry");
  const activeCustomer = customerSnapshots.find(
    ({ order }) =>
      order.orderId === desiredEvent.orderId &&
      order.subscriptionId === desiredEvent.subscriptionId &&
      order.updatedAt === activeLicenseState.occurredAt &&
      order.status === "active",
  )?.order;
  assert.ok(activeCustomer?.license, "active outcome binds an exact-time licensed customer order");
  assert.equal(activeCustomer.tier, desiredEvent.tier, "desired customer tier binding");
  assert.deepEqual(
    activeCustomer.addOnCodes,
    desiredEvent.addOnCodes,
    "desired customer add-on binding",
  );
  assert.equal(activeLicenseState.licenseRevision, activeCustomer.license.revision);
  assert.equal(activeLicenseState.keyId, activeCustomer.license.keyId);
  assert.equal(activeLicenseState.expiresAt, activeCustomer.license.expiresAt);

  const licenseVerification = readJson("example-license-verification.json");
  const claims = licenseVerification.valid.claims;
  assert.equal(claims.tenantId, desiredEvent.tenantId, "license claims tenant binding");
  assert.equal(claims.orderId, desiredEvent.orderId, "license claims order binding");
  assert.equal(
    claims.subscriptionId,
    desiredEvent.subscriptionId,
    "license claims subscription binding",
  );
  assert.equal(claims.tier, desiredEvent.tier, "license claims desired tier binding");
  assert.deepEqual(
    claims.addOnCodes,
    desiredEvent.addOnCodes,
    "license claims desired add-on binding",
  );
  assert.equal(claims.keyId, activeLicenseState.keyId, "license claims key binding");
  assert.equal(
    claims.revision,
    activeLicenseState.licenseRevision,
    "license claims revision binding",
  );
  assert.equal(claims.expiresAt, activeLicenseState.expiresAt, "license claims expiry binding");
  assert.equal(claims.orderId, activeCustomer.orderId, "license claims customer order binding");
  assert.equal(
    claims.subscriptionId,
    activeCustomer.subscriptionId,
    "license claims customer subscription binding",
  );

  // Shared-tier verification binds the exact active customer/Admin snapshot and its envelope.
  const sharedLicenseVerification = readJson("example-license-verification-shared.json");
  const sharedClaims = sharedLicenseVerification.valid.claims;
  const sharedVerifiedContext = sharedLicenseVerification.verifiedContext;
  assert.ok(sharedVerifiedContext, "shared license verification declares its verified context");
  assert.match(sharedVerifiedContext.tenantId, UUID, "shared verified tenant context is a UUID");
  assert.equal(
    sharedClaims.tenantId,
    sharedVerifiedContext.tenantId,
    "shared license claims verified tenant context",
  );
  assert.equal(
    sharedClaims.subscriptionId,
    sharedVerifiedContext.subscriptionId,
    "shared license claims verified subscription context",
  );
  const sharedActiveCustomer = customerSnapshots.find(
    ({ label }) => label === "example-order-shared-active.json",
  )?.order;
  const sharedActiveAdmin = adminSnapshots.find(
    ({ label }) => label === "example-admin-order-shared-ready.json",
  )?.order;
  assert.ok(
    sharedActiveCustomer?.license,
    "shared verification binds an active licensed customer order",
  );
  assert.ok(sharedActiveAdmin, "shared verification binds the active Admin order");
  assert.equal(
    sharedActiveCustomer.status,
    "active",
    "shared verification customer snapshot is active",
  );
  assert.equal(sharedActiveAdmin.status, "active", "shared verification Admin snapshot is active");
  assert.equal(
    sharedActiveAdmin.orderId,
    sharedActiveCustomer.orderId,
    "shared verification exact Admin order binding",
  );
  assert.equal(
    sharedActiveAdmin.subscriptionId,
    sharedActiveCustomer.subscriptionId,
    "shared verification exact Admin subscription binding",
  );
  assert.equal(
    sharedActiveAdmin.updatedAt,
    sharedActiveCustomer.updatedAt,
    "shared verification exact Admin snapshot time",
  );
  assert.equal(
    sharedActiveAdmin.revision,
    sharedActiveCustomer.revision,
    "shared verification exact Admin snapshot revision",
  );
  assert.equal(
    sharedActiveAdmin.status,
    sharedActiveCustomer.status,
    "shared verification exact Admin snapshot status",
  );
  assert.equal(
    sharedActiveAdmin.payment.status,
    "paid",
    "shared verification Admin payment is paid",
  );
  assert.ok(
    Date.parse(sharedActiveAdmin.payment.paidThrough) > Date.parse(sharedActiveAdmin.updatedAt),
    "shared verification current paid period",
  );
  assert.equal(
    sharedClaims.orderId,
    sharedActiveCustomer.orderId,
    "shared license claims order binding",
  );
  assert.equal(
    sharedClaims.subscriptionId,
    sharedActiveCustomer.subscriptionId,
    "shared license claims customer subscription binding",
  );
  assert.equal(sharedClaims.tier, sharedActiveCustomer.tier, "shared license claims tier binding");
  assert.equal(sharedClaims.tier, "shared", "shared license claims shared tier");
  assert.deepEqual(
    sharedClaims.addOnCodes,
    sharedActiveCustomer.addOnCodes,
    "shared license claims add-on binding",
  );
  assert.equal(
    sharedClaims.keyId,
    sharedActiveCustomer.license.keyId,
    "shared license claims key binding",
  );
  assert.equal(
    sharedClaims.revision,
    sharedActiveCustomer.license.revision,
    "shared license claims revision binding",
  );
  assert.equal(
    sharedClaims.expiresAt,
    sharedActiveCustomer.license.expiresAt,
    "shared license claims expiry binding",
  );
  assert.ok(
    Date.parse(sharedClaims.expiresAt) > Date.parse(sharedActiveCustomer.updatedAt),
    "shared license claims expiry is current",
  );

  for (const [file, [document, exampleName]] of fixtureExample) {
    assert.ok(fixtureFiles.includes(file), `mapped fixture ${file} exists`);
    const fixture = readJson(file);
    assert.deepEqual(
      fixturePayload(fixture),
      document.components.examples[exampleName].value,
      `${file} matches OpenAPI example ${exampleName}`,
    );
  }

  // Branch coverage for the states the consumer sign-off named explicitly.
  assert.equal(
    readJson("example-checkout-pending.json").response.checkoutUrl,
    null,
    "the contract keeps an example for an order whose checkout is not yet available",
  );
  assert.equal(
    readJson("example-admin-order-approval-pending.json").order.approval.status,
    "pending",
    "the patient-admin queue state has a pending-approval example",
  );
  assert.equal(
    readJson("example-order-rejected.json").order.status,
    "rejected",
    "the customer rejection state has an example",
  );
  const failedFulfillment = readJson("example-admin-order-failed.json").order.fulfillment;
  assert.equal(failedFulfillment.status, "failed", "the failed fulfillment state has an example");
  assert.equal(failedFulfillment.failureCode, "binding_mismatch", "failed fulfillment sets a code");

  // Structural freeze of the two published OpenAPI documents. This runs after
  // every targeted OpenAPI check so a specific regression keeps its actionable
  // diagnostic; anything the earlier checks do not name fails here. Only
  // description fields (the approved prose leaf) are excluded from the digest.
  assertFrozenOpenApiStructure(customer, "customer.openapi.yaml", structureDigests);
  assertFrozenOpenApiStructure(admin, "admin.openapi.yaml", structureDigests);

  // Event schema metadata and shared shape.
  for (const [name, schema] of [
    ["license-desired", licenseDesired],
    ["license-state", licenseState],
  ]) {
    assert.equal(schema.$schema, "https://json-schema.org/draft/2020-12/schema");
    assert.equal(
      schema.$id,
      `https://api.teck.cloud/contracts/commerce/v1/${name}-event.schema.json`,
    );
    for (const field of [
      "messageId",
      "occurredAt",
      "tenantId",
      "orderId",
      "subscriptionId",
      "revision",
    ])
      assert.ok(schema.required.includes(field), `${name} carries ${field}`);
    assert.equal(schema.properties.tenantId.format, "uuid");
    assert.equal(schema.properties.revision.maximum, MAX_UINT32);
    assert.equal(schema.additionalProperties, false);
    assert.equal(schema.oneOf.length, 2, `${name} distinguishes active/desired branches`);
  }
  assert.deepEqual(Object.keys(licenseDesired.properties).sort(), [
    "addOnCodes",
    "enabled",
    "messageId",
    "notAfter",
    "occurredAt",
    "orderId",
    "revision",
    "subscriptionId",
    "tenantId",
    "tier",
  ]);
  assert.deepEqual(Object.keys(licenseState.properties).sort(), [
    "desiredRevision",
    "expiresAt",
    "keyId",
    "licenseRevision",
    "messageId",
    "occurredAt",
    "orderId",
    "revision",
    "state",
    "subscriptionId",
    "tenantId",
  ]);

  // Edge topology: public routes, service documents, token and transport bindings.
  function assertExactKeys(value, keys, label) {
    assert.ok(
      value !== null && typeof value === "object" && !Array.isArray(value),
      `${label} must be an object`,
    );
    assert.deepEqual(
      Object.keys(value).sort(),
      [...keys].sort(),
      `${label} must declare exactly ${keys.join(", ")}`,
    );
  }

  assertExactKeys(
    topology,
    ["catalogue", "documents", "routes", "schemaVersion", "tokenProfiles", "transportProfiles"],
    "edge-topology.json",
  );
  assert.equal(topology.schemaVersion, 1, "edge-topology.json schemaVersion must be 1");

  const documentsByCluster = new Map();
  const topologyDocumentIds = new Set();
  const topologyDocumentPaths = new Set();
  assert.ok(Array.isArray(topology.documents), "edge-topology.json documents must be an array");
  for (const [index, document] of topology.documents.entries()) {
    assertExactKeys(
      document,
      ["clusterId", "service", "majorVersion", "documentId", "documentPath"],
      `edge-topology.json documents[${index}]`,
    );
    const label = `topology document ${index}`;
    assert.ok(
      ["orders", "licensing"].includes(document.service),
      `${label} service ${document.service} must be orders or licensing`,
    );
    assert.ok(
      Number.isInteger(document.majorVersion) && document.majorVersion >= 1,
      `${label} majorVersion ${document.majorVersion} must be an integer >= 1`,
    );
    assert.equal(
      document.clusterId,
      document.documentId,
      `${label} clusterId ${document.clusterId} must equal documentId ${document.documentId}`,
    );
    assert.equal(
      document.documentId,
      `${document.service}-v${document.majorVersion}`,
      `${label} documentId ${document.documentId} must match the service and majorVersion (${document.service}-v${document.majorVersion})`,
    );
    assert.equal(
      document.documentPath,
      `/openapi/${document.documentId}.json`,
      `${label} documentPath ${document.documentPath} must be /openapi/${document.documentId}.json`,
    );
    assert.equal(
      topologyDocumentIds.has(document.documentId),
      false,
      `${label} duplicates documentId ${document.documentId}`,
    );
    assert.equal(
      documentsByCluster.has(document.clusterId),
      false,
      `${label} duplicates clusterId ${document.clusterId}`,
    );
    assert.equal(
      topologyDocumentPaths.has(document.documentPath),
      false,
      `${label} duplicates documentPath ${document.documentPath}`,
    );
    topologyDocumentIds.add(document.documentId);
    documentsByCluster.set(document.clusterId, document);
    topologyDocumentPaths.add(document.documentPath);
  }
  assert.deepEqual(
    [...topologyDocumentIds].sort(),
    ["licensing-v1", "orders-v1"],
    "edge-topology.json must declare exactly the orders-v1 and licensing-v1 documents",
  );

  assert.ok(
    Array.isArray(topology.routes) && topology.routes.length > 0,
    "edge-topology.json routes must be a non-empty array",
  );
  const declaredOperations = [
    ...operationsOf(customer).map(({ method, route, operation }) => ({
      edge: "customer",
      method: method.toUpperCase(),
      path: route,
      operationId: operation.operationId,
    })),
    ...operationsOf(admin).map(({ method, route, operation }) => ({
      edge: "admin",
      method: method.toUpperCase(),
      path: route,
      operationId: operation.operationId,
    })),
  ];
  const declaredOperationsByKey = new Map(
    declaredOperations.map((operation) => [
      `${operation.edge} ${operation.method} ${operation.path} ${operation.operationId}`,
      operation,
    ]),
  );
  const routeOperationIds = new Set();
  const routeTargets = new Set();
  const matchedOperations = new Map();
  for (const [index, route] of topology.routes.entries()) {
    assertExactKeys(
      route,
      ["edge", "operationId", "method", "path", "clusterId"],
      `edge-topology.json routes[${index}]`,
    );
    const label = `edge route ${index}`;
    assert.equal(
      typeof route.method,
      "string",
      `edge-topology.json routes[${index}] method must be a string`,
    );
    assert.equal(
      typeof route.path,
      "string",
      `edge-topology.json routes[${index}] path must be a string`,
    );
    assert.ok(
      ["customer", "admin"].includes(route.edge),
      `${label} (${route.operationId}) edge must be customer or admin`,
    );
    assert.equal(
      route.method,
      route.method.toUpperCase(),
      `${label} (${route.operationId}) method must be uppercase`,
    );
    assert.ok(
      ["GET", "PUT", "POST"].includes(route.method),
      `${label} (${route.operationId}) method ${route.method} must be GET, PUT or POST`,
    );
    assert.ok(
      route.path.startsWith("/v1/"),
      `${label} (${route.operationId}) path ${route.path} must start with /v1/`,
    );
    assert.equal(
      route.path.includes("*"),
      false,
      `${label} (${route.operationId}) path ${route.path} must not contain a wildcard`,
    );
    assert.equal(
      routeOperationIds.has(route.operationId),
      false,
      `duplicate edge route operationId ${route.operationId}`,
    );
    routeOperationIds.add(route.operationId);
    const routeTarget = `${route.method} ${route.path}`;
    assert.equal(
      routeTargets.has(routeTarget),
      false,
      `duplicate edge route target ${routeTarget} (${route.operationId})`,
    );
    routeTargets.add(routeTarget);
    const targetDocument = documentsByCluster.get(route.clusterId);
    assert.ok(
      targetDocument,
      `edge route ${route.operationId} references unknown cluster ${route.clusterId}`,
    );
    assert.equal(
      targetDocument.service,
      "orders",
      `edge route ${route.operationId} may target only Orders; ${route.clusterId} serves ${targetDocument.service}`,
    );
    const publicDocument = route.edge === "customer" ? customer : admin;
    const operation = publicDocument.paths?.[route.path]?.[route.method.toLowerCase()];
    assert.ok(
      operation?.operationId,
      `edge route ${route.operationId} must map to an operation at ${route.method} ${route.path} in the ${route.edge} document`,
    );
    assert.equal(
      operation.operationId,
      route.operationId,
      `edge route ${route.operationId} must map to operationId ${route.operationId} at ${route.method} ${route.path}`,
    );
    const operationKey = `${route.edge} ${route.method} ${route.path} ${route.operationId}`;
    assert.ok(
      declaredOperationsByKey.has(operationKey),
      `edge route ${route.operationId} invents a public operation mapping at ${route.method} ${route.path}`,
    );
    matchedOperations.set(operationKey, (matchedOperations.get(operationKey) ?? 0) + 1);
  }
  for (const operation of declaredOperations) {
    const operationKey = `${operation.edge} ${operation.method} ${operation.path} ${operation.operationId}`;
    const matches = matchedOperations.get(operationKey) ?? 0;
    assert.equal(
      matches,
      1,
      `${operation.edge} operation ${operation.operationId} ${operation.method} ${operation.path} is ${matches === 0 ? "missing from" : "duplicated in"} edge-topology.json routes`,
    );
  }
  assert.equal(
    topology.routes.length,
    declaredOperations.length,
    `edge-topology.json routes must map every public operation exactly once; ${topology.routes.length} routes cover ${declaredOperations.length} operations`,
  );

  // Frozen public operation inventory: the topology must match the hardcoded
  // ten-operation surface exactly, so a route mutation cannot be validated
  // against a coordinated document mutation.
  const observedTopologyOperations = new Set();
  for (const [index, route] of topology.routes.entries()) {
    const key = `${route.edge} ${route.method} ${route.path} ${route.operationId}`;
    assert.ok(
      FROZEN_OPERATION_KEYS.has(key),
      `frozen public operation inventory: edge-topology.json route ${index} (${key}) is not one of the ${FROZEN_PUBLIC_OPERATIONS.length} frozen public operations`,
    );
    observedTopologyOperations.add(key);
  }
  for (const key of FROZEN_OPERATION_KEYS)
    assert.ok(
      observedTopologyOperations.has(key),
      `frozen public operation inventory: edge-topology.json is missing ${key}`,
    );
  assert.equal(
    observedTopologyOperations.size,
    FROZEN_PUBLIC_OPERATIONS.length,
    `frozen public operation inventory: edge-topology.json must declare exactly ${FROZEN_PUBLIC_OPERATIONS.length} public operations; found ${observedTopologyOperations.size}`,
  );

  const EXPECTED_TOKEN_PROFILES = new Map([
    [
      "commerce-customer|storefront",
      { audience: "commerce-orders-http", authorizedParty: "commerce-customer-gateway" },
    ],
    [
      "commerce-admin|admin",
      { audience: "commerce-orders-http", authorizedParty: "commerce-admin-gateway" },
    ],
    [
      "commerce-admin|commerce-orders-workload",
      { audience: "commerce-licensing-grpc", authorizedParty: "commerce-orders-workload" },
    ],
    [
      "commerce-admin|commerce-licensing-workload",
      { audience: "commerce-orders-grpc", authorizedParty: "commerce-licensing-workload" },
    ],
  ]);
  assert.ok(
    Array.isArray(topology.tokenProfiles),
    "edge-topology.json tokenProfiles must be an array",
  );
  const tokenBindings = new Set();
  const matchedTokenProfiles = new Set();
  for (const [index, profile] of topology.tokenProfiles.entries()) {
    assertExactKeys(
      profile,
      ["realm", "requester", "audience", "authorizedParty"],
      `edge-topology.json tokenProfiles[${index}]`,
    );
    const label = `token profile ${index} (${profile.realm}/${profile.requester})`;
    const expectedRealm =
      profile.requester === "storefront" ? "commerce-customer" : "commerce-admin";
    assert.equal(
      profile.realm,
      expectedRealm,
      `${label} is cross-realm; ${profile.requester} must use the ${expectedRealm} realm`,
    );
    assert.ok(
      ["commerce-customer", "commerce-admin"].includes(profile.realm),
      `${label} realm ${profile.realm} must be commerce-customer or commerce-admin`,
    );
    const binding = `${profile.realm}|${profile.requester}`;
    assert.equal(
      tokenBindings.has(binding),
      false,
      `duplicate token profile ${profile.realm}/${profile.requester}`,
    );
    tokenBindings.add(binding);
    const expected = EXPECTED_TOKEN_PROFILES.get(binding);
    assert.ok(expected, `unknown token profile ${profile.realm}/${profile.requester}`);
    assert.equal(
      profile.audience,
      expected.audience,
      `${label} audience must be ${expected.audience}`,
    );
    assert.equal(
      profile.authorizedParty,
      expected.authorizedParty,
      `${label} authorizedParty must be ${expected.authorizedParty}`,
    );
    matchedTokenProfiles.add(binding);
  }
  for (const binding of EXPECTED_TOKEN_PROFILES.keys())
    assert.ok(
      matchedTokenProfiles.has(binding),
      `edge-topology.json is missing token profile ${binding}`,
    );
  assert.equal(
    topology.tokenProfiles.length,
    EXPECTED_TOKEN_PROFILES.size,
    `edge-topology.json must declare exactly ${EXPECTED_TOKEN_PROFILES.size} token profiles`,
  );

  const EXPECTED_TRANSPORT_PROFILES = new Map([
    ["storefront->commerce-customer-gateway", { wire: "http", fixtureCleartext: "never" }],
    ["admin->commerce-admin-gateway", { wire: "http", fixtureCleartext: "never" }],
    [
      "commerce-customer-gateway->commerce-orders-http",
      { wire: "http", fixtureCleartext: "loopback-only" },
    ],
    [
      "commerce-admin-gateway->commerce-orders-http",
      { wire: "http", fixtureCleartext: "loopback-only" },
    ],
    [
      "commerce-orders-workload->commerce-licensing-grpc",
      { wire: "grpc", fixtureCleartext: "loopback-only" },
    ],
    [
      "commerce-licensing-workload->commerce-orders-grpc",
      { wire: "grpc", fixtureCleartext: "loopback-only" },
    ],
  ]);
  assert.ok(
    Array.isArray(topology.transportProfiles),
    "edge-topology.json transportProfiles must be an array",
  );
  const transportPairs = new Set();
  const matchedTransportProfiles = new Set();
  for (const [index, profile] of topology.transportProfiles.entries()) {
    assertExactKeys(
      profile,
      ["from", "to", "wire", "protectedScheme", "fixtureCleartext"],
      `edge-topology.json transportProfiles[${index}]`,
    );
    const pair = `${profile.from}->${profile.to}`;
    const label = `transport profile ${index} (${pair})`;
    assert.equal(transportPairs.has(pair), false, `duplicate transport profile ${pair}`);
    transportPairs.add(pair);
    const expected = EXPECTED_TRANSPORT_PROFILES.get(pair);
    assert.ok(expected, `unknown transport profile pair ${pair}`);
    assert.equal(profile.protectedScheme, "https", `${label} protectedScheme must be https`);
    assert.equal(profile.wire, expected.wire, `${label} wire must be ${expected.wire}`);
    assert.equal(
      profile.fixtureCleartext,
      expected.fixtureCleartext,
      `${label} fixtureCleartext must be ${expected.fixtureCleartext}`,
    );
    matchedTransportProfiles.add(pair);
  }
  for (const pair of EXPECTED_TRANSPORT_PROFILES.keys())
    assert.ok(
      matchedTransportProfiles.has(pair),
      `edge-topology.json is missing transport profile ${pair}`,
    );
  assert.equal(
    topology.transportProfiles.length,
    EXPECTED_TRANSPORT_PROFILES.size,
    `edge-topology.json must declare exactly ${EXPECTED_TRANSPORT_PROFILES.size} transport profiles`,
  );

  assertExactKeys(
    topology.catalogue,
    ["customer", "admin", "scheme", "auth"],
    "edge-topology.json catalogue",
  );
  assert.equal(topology.catalogue.scheme, "https", "catalogue.scheme must be https");
  assert.equal(topology.catalogue.auth, "anonymous", "catalogue.auth must be anonymous");
  for (const [edge, listener, client] of [
    ["customer", "gateway", "storefront-scalar"],
    ["admin", "loopback", "admin-scalar"],
  ]) {
    const surface = topology.catalogue[edge];
    assertExactKeys(surface, ["listener", "client"], `catalogue.${edge}`);
    assert.equal(surface.listener, listener, `catalogue.${edge}.listener must be ${listener}`);
    assert.equal(surface.client, client, `catalogue.${edge}.client must be ${client}`);
  }

  // Protobuf structure.
  function parseProto(file, base = grpc, { requireTimestampImport = true } = {}) {
    const text = fs.readFileSync(path.join(base, file), "utf8");
    assert.match(text, /^syntax = "proto3";/m, `${file} uses proto3`);
    if (requireTimestampImport)
      assert.match(
        text,
        /^import "google\/protobuf\/timestamp\.proto";/m,
        `${file} imports timestamps`,
      );
    assert.doesNotMatch(text, /\brequired\b|\bextend\b|\bgroup\b/, `${file} uses no proto2 syntax`);
    const packageName = text.match(/^package ([a-z0-9_.]+);$/m)?.[1];
    const services = [...text.matchAll(/service (\w+) \{([^{}]*)\}/g)].map((match) => ({
      name: match[1],
      rpcs: [
        ...match[2].matchAll(
          /rpc\s+(\w+)\s*\(\s*(stream\s+)?(\w+)\s*\)\s*returns\s*\(\s*(stream\s+)?(\w+)\s*\)/g,
        ),
      ].map((rpc) => ({
        name: rpc[1],
        request: rpc[3],
        response: rpc[5],
        clientStreaming: Boolean(rpc[2]),
        serverStreaming: Boolean(rpc[4]),
      })),
    }));
    const messageMatches = [...text.matchAll(/message (\w+) \{([^{}]*)\}/g)];
    const messages = new Map();
    for (const match of messageMatches) {
      const fields = [
        ...match[2].matchAll(
          /^\s*(?:(optional|repeated) )?([A-Za-z_.][\w.]*) ([a-z][a-z0-9_]*) = (\d+);$/gm,
        ),
      ].map((field) => ({
        label: field[1] ?? null,
        type: field[2],
        name: field[3],
        number: Number(field[4]),
      }));
      messages.set(match[1], fields);
    }
    const enums = new Map();
    for (const match of text.matchAll(/enum (\w+) \{([^{}]*)\}/g)) {
      const values = [...match[2].matchAll(/^\s*([A-Z][A-Z0-9_]*) = (\d+);$/gm)].map((value) => ({
        name: value[1],
        number: Number(value[2]),
      }));
      enums.set(match[1], values);
    }
    return {
      file,
      text,
      packageName,
      services,
      messages,
      messageNames: messageMatches.map((match) => match[1]),
      enums,
    };
  }

  function assertSequentialFields(proto, messageName) {
    const fields = proto.messages.get(messageName);
    assert.ok(fields, `${proto.file} defines message ${messageName}`);
    for (const [index, field] of fields.entries())
      assert.equal(
        field.number,
        index + 1,
        `${proto.file} ${messageName}.${field.name} must use field number ${index + 1}`,
      );
    for (const field of fields)
      assert.ok(
        field.number < 19000 || field.number > 19999,
        `${messageName}.${field.name} must not use reserved field numbers`,
      );
    return fields;
  }

  function assertNonStreaming(proto) {
    assert.ok(proto.services.length > 0, `${proto.file} defines at least one service`);
    for (const service of proto.services)
      for (const rpc of service.rpcs)
        assert.equal(
          rpc.clientStreaming || rpc.serverStreaming,
          false,
          `${proto.file} ${service.name}.${rpc.name} must be non-streaming with no stream request or response; every frozen RPC is a unary call`,
        );
  }

  function assertSingleMessageResolution(proto) {
    const definitions = new Map();
    for (const name of proto.messageNames) definitions.set(name, (definitions.get(name) ?? 0) + 1);
    for (const service of proto.services)
      for (const rpc of service.rpcs)
        for (const [kind, type] of [
          ["request", rpc.request],
          ["response", rpc.response],
        ])
          assert.equal(
            definitions.get(type) ?? 0,
            1,
            `${proto.file} ${service.name}.${rpc.name} ${kind} ${type} must resolve to exactly one message defined in ${proto.file}`,
          );
  }

  // Published v1 source baseline. These declarations are frozen at commit
  // 32e6421d7595582600ceaa9411bc26454ee966d3 (orders.proto blob
  // 404c5b912e549fe9364782113da1039222fa998f, licensing.proto blob
  // 3de6dedcf81f2731082df12a4e96d50441908dab; both are byte-identical to the
  // files in this tree today). The cutover compares v2 against this hardcoded
  // baseline, never against the mutable v1 files, so a mutated v1 source fails
  // its own baseline assertion instead of silently redefining what v2 must keep.
  const PUBLISHED_V1_RETAINED_MESSAGES = {
    orders: {
      CheckCurrentEntitlementRequest: [
        { label: null, type: "string", name: "tenant_id", number: 1 },
        { label: null, type: "string", name: "order_id", number: 2 },
        { label: null, type: "string", name: "subscription_id", number: 3 },
        { label: null, type: "uint32", name: "desired_revision", number: 4 },
      ],
      CheckCurrentEntitlementResponse: [{ label: null, type: "bool", name: "eligible", number: 1 }],
    },
    licensing: {
      LicenseEnvelope: [
        { label: null, type: "string", name: "document", number: 1 },
        { label: null, type: "string", name: "key_id", number: 2 },
        { label: null, type: "uint32", name: "revision", number: 3 },
        { label: null, type: "google.protobuf.Timestamp", name: "expires_at", number: 4 },
      ],
      GetCurrentLicenseRequest: [
        { label: null, type: "string", name: "tenant_id", number: 1 },
        { label: null, type: "string", name: "order_id", number: 2 },
        { label: null, type: "string", name: "subscription_id", number: 3 },
        { label: null, type: "uint32", name: "desired_revision", number: 4 },
      ],
      GetCurrentLicenseResponse: [
        { label: null, type: "LicenseEnvelope", name: "license", number: 1 },
      ],
      VerifyLicenseRequest: [
        { label: null, type: "string", name: "document", number: 1 },
        { label: null, type: "string", name: "expected_tenant_id", number: 2 },
        { label: null, type: "string", name: "expected_subscription_id", number: 3 },
      ],
      VerifyLicenseResponse: [
        { label: null, type: "bool", name: "valid", number: 1 },
        { label: null, type: "LicenseClaims", name: "claims", number: 2 },
        { label: null, type: "RejectionCode", name: "rejection", number: 3 },
      ],
      LicenseClaims: [
        { label: null, type: "string", name: "tenant_id", number: 1 },
        { label: null, type: "string", name: "order_id", number: 2 },
        { label: null, type: "string", name: "subscription_id", number: 3 },
        { label: null, type: "Tier", name: "tier", number: 4 },
        { label: "repeated", type: "string", name: "add_on_codes", number: 5 },
        { label: null, type: "uint32", name: "revision", number: 6 },
        { label: null, type: "string", name: "key_id", number: 7 },
        { label: null, type: "google.protobuf.Timestamp", name: "expires_at", number: 8 },
      ],
    },
  };
  const PUBLISHED_V1_RETAINED_ENUMS = {
    orders: {},
    licensing: {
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
  };

  function assertPublishedV1Baseline(proto, baseline, label) {
    for (const [messageName, fields] of Object.entries(PUBLISHED_V1_RETAINED_MESSAGES[baseline]))
      assert.deepEqual(
        proto.messages.get(messageName),
        fields,
        `${label} ${messageName} must match the published v1 contract at commit 32e6421d7595582600ceaa9411bc26454ee966d3; expected ${JSON.stringify(fields)}; found ${JSON.stringify(proto.messages.get(messageName))}`,
      );
    for (const [enumName, values] of Object.entries(PUBLISHED_V1_RETAINED_ENUMS[baseline]))
      assert.deepEqual(
        proto.enums.get(enumName),
        values,
        `${label} ${enumName} must match the published v1 contract at commit 32e6421d7595582600ceaa9411bc26454ee966d3; expected ${JSON.stringify(values)}; found ${JSON.stringify(proto.enums.get(enumName))}`,
      );
  }

  const orders = parseProto("orders.proto");
  assert.equal(orders.packageName, "teck.cloud.commerce.orders.v1");
  assert.deepEqual(
    orders.services.map(({ name }) => name),
    ["Orders"],
    "orders.proto defines the Orders service",
  );
  assert.deepEqual(
    orders.services[0].rpcs.map(({ name }) => name),
    [
      "GetCatalog",
      "GetBasket",
      "PutBasket",
      "CreateOrder",
      "ListCustomerOrders",
      "GetCustomerOrder",
      "ListAdminOrders",
      "GetAdminOrder",
      "DecideOrder",
      "RecordPlacementEvidence",
      "CheckCurrentEntitlement",
    ],
  );
  assertNonStreaming(orders);
  const orderRpc = new Map(orders.services[0].rpcs.map((rpc) => [rpc.name, rpc]));
  assert.equal(orderRpc.get("GetBasket").response, "Basket");
  assert.equal(orderRpc.get("PutBasket").response, "Basket");
  assert.equal(orderRpc.get("CreateOrder").response, "CreateOrderResponse");
  assert.equal(orderRpc.get("CheckCurrentEntitlement").request, "CheckCurrentEntitlementRequest");
  assert.equal(orderRpc.get("CheckCurrentEntitlement").response, "CheckCurrentEntitlementResponse");
  for (const [, , , rpc, request, actionFields] of adminMutationRoutes) {
    assert.equal(orderRpc.get(rpc).request, request, `${rpc} request carries its route target`);
    assert.equal(orderRpc.get(rpc).response, `${rpc}Response`, `${rpc} response type`);
    assert.deepEqual(
      orders.messages.get(request),
      [...actionFields, ["uint32", "expected_revision"], ["string", "order_id"]].map(
        ([type, name], index) => ({ label: null, type, name, number: index + 1 }),
      ),
      `${request} preserves action fields and appends order_id at tag 4 (tenant and actor are delegated)`,
    );
  }

  for (const messageName of orders.messages.keys()) assertSequentialFields(orders, messageName);
  const entitlementRequest = orders.messages.get("CheckCurrentEntitlementRequest");
  assert.deepEqual(
    entitlementRequest.map(({ name, number }) => [name, number]),
    [
      ["tenant_id", 1],
      ["order_id", 2],
      ["subscription_id", 3],
      ["desired_revision", 4],
    ],
  );
  assert.deepEqual(
    orders.messages.get("CheckCurrentEntitlementResponse").map(({ name }) => name),
    ["eligible"],
  );
  for (const messageName of ["CustomerOrder", "AdminOrder", "License", "Money", "Basket"])
    assert.ok(orders.messages.has(messageName), `orders.proto defines ${messageName}`);
  const adminOrderFields = orders.messages.get("AdminOrder").map(({ name }) => name);
  assert.deepEqual(adminOrderFields.slice(9), ["payment", "approval", "fulfillment", "audit"]);
  assert.equal(
    orders.messages.get("AdminOrder").some(({ name }) => name === "license"),
    false,
  );
  const customerOrderFields = orders.messages.get("CustomerOrder");
  assert.deepEqual(customerOrderFields.slice(-3), [
    { label: null, type: "google.protobuf.Timestamp", name: "updated_at", number: 9 },
    { label: null, type: "License", name: "license", number: 10 },
    { label: "optional", type: "uint32", name: "desired_revision", number: 11 },
  ]);
  for (const enumName of [
    "Tier",
    "OrderStatus",
    "PaymentStatus",
    "ApprovalStatus",
    "FulfillmentStatus",
    "FulfillmentFailureCode",
    "Decision",
    "AuditAction",
  ]) {
    const values = orders.enums.get(enumName);
    assert.ok(values, `orders.proto defines enum ${enumName}`);
    assert.equal(values[0].number, 0, `${enumName} starts at zero`);
    assert.match(values[0].name, /_UNSPECIFIED$/, `${enumName} first value is UNSPECIFIED`);
    assert.equal(new Set(values.map(({ number }) => number)).size, values.length);
  }
  assertPublishedV1Baseline(orders, "orders", "orders.proto");

  const licensing = parseProto("licensing.proto");
  assert.equal(licensing.packageName, "teck.cloud.commerce.licensing.v1");
  assert.deepEqual(
    licensing.services.map(({ name }) => name),
    ["Licensing"],
  );
  assert.deepEqual(
    licensing.services[0].rpcs.map(({ name }) => name),
    ["GetCurrentLicense", "VerifyLicense"],
  );
  assertNonStreaming(licensing);
  for (const messageName of licensing.messages.keys())
    assertSequentialFields(licensing, messageName);
  assert.deepEqual(
    licensing.messages.get("GetCurrentLicenseRequest").map(({ name, number }) => [name, number]),
    [
      ["tenant_id", 1],
      ["order_id", 2],
      ["subscription_id", 3],
      ["desired_revision", 4],
    ],
  );
  assert.deepEqual(
    licensing.messages.get("VerifyLicenseResponse").map(({ name, number }) => [name, number]),
    [
      ["valid", 1],
      ["claims", 2],
      ["rejection", 3],
    ],
  );
  const rejectionValues = licensing.enums.get("RejectionCode");
  assert.deepEqual(
    rejectionValues.map(({ name }) => name),
    [
      "REJECTION_CODE_UNSPECIFIED",
      "REJECTION_CODE_INVALID_SIGNATURE",
      "REJECTION_CODE_EXPIRED",
      "REJECTION_CODE_REVOKED",
      "REJECTION_CODE_WRONG_BINDING",
      "REJECTION_CODE_UNKNOWN_KEY",
    ],
  );
  assert.equal(rejectionValues[0].number, 0);
  const claimsFields = licensing.messages.get("LicenseClaims").map(({ name }) => name);
  assert.deepEqual(claimsFields, [
    "tenant_id",
    "order_id",
    "subscription_id",
    "tier",
    "add_on_codes",
    "revision",
    "key_id",
    "expires_at",
  ]);
  assertPublishedV1Baseline(licensing, "licensing", "licensing.proto");

  // Private v2 cutover contracts.
  const ordersV2 = parseProto("orders.proto", internalRoot, {
    requireTimestampImport: false,
  });
  assert.equal(
    ordersV2.packageName,
    "teck.cloud.commerce.orders.v2",
    "Orders v2 package must be teck.cloud.commerce.orders.v2",
  );
  assert.match(
    ordersV2.text,
    /^option csharp_namespace = "Teck\.Cloud\.Commerce\.Orders\.V2";$/m,
    "Orders v2 must declare csharp_namespace Teck.Cloud.Commerce.Orders.V2",
  );
  assert.deepEqual(
    ordersV2.services.map(({ name }) => name),
    ["Orders"],
    "Orders v2 defines exactly the Orders service",
  );
  assert.deepEqual(
    ordersV2.services[0].rpcs.map(({ name, request, response }) => [name, request, response]),
    [
      [
        "CheckCurrentEntitlement",
        "CheckCurrentEntitlementRequest",
        "CheckCurrentEntitlementResponse",
      ],
    ],
    "Orders v2 exposes exactly the CheckCurrentEntitlement RPC",
  );
  assertNonStreaming(ordersV2);
  assertSingleMessageResolution(ordersV2);
  assert.deepEqual(
    [...ordersV2.messages.keys()].sort(),
    ["CheckCurrentEntitlementRequest", "CheckCurrentEntitlementResponse"],
    "Orders v2 defines exactly the entitlement request and response messages",
  );
  for (const messageName of ordersV2.messages.keys()) {
    assertSequentialFields(ordersV2, messageName);
    assert.deepEqual(
      ordersV2.messages.get(messageName),
      orders.messages.get(messageName),
      `Orders v2 ${messageName} must preserve the v1 field list`,
    );
  }

  const licensingV2 = parseProto("licensing.proto", internalRoot);
  assert.equal(
    licensingV2.packageName,
    "teck.cloud.commerce.licensing.v2",
    "Licensing v2 package must be teck.cloud.commerce.licensing.v2",
  );
  assert.match(
    licensingV2.text,
    /^option csharp_namespace = "Teck\.Cloud\.Commerce\.Licensing\.V2";$/m,
    "Licensing v2 must declare csharp_namespace Teck.Cloud.Commerce.Licensing.V2",
  );
  assert.deepEqual(
    licensingV2.services.map(({ name }) => name),
    ["Licensing"],
    "Licensing v2 defines exactly the Licensing service",
  );
  assert.deepEqual(
    licensingV2.services[0].rpcs.map(({ name, request, response }) => [name, request, response]),
    [
      ["GetCurrentLicense", "GetCurrentLicenseRequest", "GetCurrentLicenseResponse"],
      ["VerifyLicense", "VerifyLicenseRequest", "VerifyLicenseResponse"],
    ],
    "Licensing v2 exposes exactly GetCurrentLicense and VerifyLicense with their frozen v1 request and response types",
  );
  assertNonStreaming(licensingV2);
  assertSingleMessageResolution(licensingV2);
  assert.deepEqual(
    [...licensingV2.messages.keys()].sort(),
    [
      "GetCurrentLicenseRequest",
      "GetCurrentLicenseResponse",
      "LicenseClaims",
      "LicenseEnvelope",
      "VerifyLicenseRequest",
      "VerifyLicenseResponse",
    ],
    "Licensing v2 defines exactly the v1 message set",
  );
  assert.deepEqual(
    [...licensingV2.enums.keys()].sort(),
    ["RejectionCode", "Tier"],
    "Licensing v2 defines exactly the v1 enum set",
  );
  for (const messageName of licensingV2.messages.keys()) {
    assert.deepEqual(
      licensingV2.messages.get(messageName),
      licensing.messages.get(messageName),
      `Licensing v2 ${messageName} must preserve the v1 field list`,
    );
    assertSequentialFields(licensingV2, messageName);
  }
  for (const enumName of licensingV2.enums.keys())
    assert.deepEqual(
      licensingV2.enums.get(enumName),
      licensing.enums.get(enumName),
      `Licensing v2 ${enumName} must preserve the v1 values`,
    );

  // Schema-only harness project.
  const projectPath = path.join(grpc, "Commerce.Contract.Protos.csproj");
  const project = fs.readFileSync(projectPath, "utf8");
  assert.match(project, /<PackageReference Include="Grpc\.Tools" PrivateAssets="all" \/>/);
  assert.match(project, /<PackageReference Include="Google\.Protobuf" \/>/);
  assert.doesNotMatch(
    project,
    /<ProjectReference/,
    "schema harness has no runtime project references",
  );
  for (const proto of ["orders.proto", "licensing.proto"])
    assert.match(
      project,
      new RegExp(`<Protobuf Include="${proto}" GrpcServices="None" />`),
      `${proto} compiles without server/client generation`,
    );
  const protobufEntries = [...project.matchAll(/<Protobuf\b([^>]*)\/>/g)].map((match) => match[1]);
  for (const proto of ["../v2/orders.proto", "../v2/licensing.proto"]) {
    const attributes = protobufEntries.find(
      (entry) => entry.match(/\bInclude="([^"]+)"/)?.[1] === proto,
    );
    assert.ok(attributes, `contract harness compiles ${proto}`);
    assert.match(
      attributes,
      /\bGrpcServices="None"/,
      `${proto} compiles without server/client generation`,
    );
  }
  assert.ok(
    fs.existsSync(path.join(grpc, "packages.lock.json")),
    "protobuf harness has a checked-in package lock",
  );
  assert.ok(fs.existsSync(path.join(root, "README.md")), "contract README exists");

  return {
    operations: operationsOf(customer).length + operationsOf(admin).length,
    edgeRoutes: topology.routes.length,
    serviceDocuments: topology.documents.length,
    transportProfiles: topology.transportProfiles.length,
    fixtures: fixtureFiles.length,
    eventSchemas: 2,
    protobufMessages: orders.messages.size + licensing.messages.size,
    licenseMatrix: true,
  };
}

const CANDIDATE_ADMIN_WORKSPACE_FILE = "admin-workspace.candidate.openapi.yaml";
const CANDIDATE_ADMIN_WORKSPACE_OPERATIONS = [
  {
    method: "get",
    path: "/v1/admin/commerce/organizations",
    operationId: "searchAdminCommerceOrganizations",
    successSchema: "OrganizationPage",
    successExamples: { mixedCase: "OrganizationSearchMixedCase" },
    responses: ["200", "400", "401", "403", "503"],
    errorCodes: {
      400: ["invalid_request"],
      401: ["unauthenticated"],
      403: ["forbidden"],
      503: ["dependency_unavailable"],
    },
    parameters: ["OrganizationName", "Limit", "Cursor"],
  },
  {
    method: "get",
    path: "/v1/admin/commerce/order-lookup/{orderId}",
    operationId: "resolveAdminCommerceOrder",
    successSchema: "Organization",
    successExamples: { found: "OrderLookupOrganization" },
    responses: ["200", "400", "401", "403", "404", "503"],
    errorCodes: {
      400: ["invalid_request"],
      401: ["unauthenticated"],
      403: ["forbidden"],
      404: ["not_found"],
      503: ["dependency_unavailable"],
    },
    parameters: ["OrderId"],
  },
  {
    method: "get",
    path: "/v1/admin/commerce/tenants/{tenantId}/workspace",
    operationId: "getAdminCommerceWorkspace",
    successSchema: "Workspace",
    successExamples: { empty: "AdminWorkspaceEmpty", recent: "AdminWorkspaceRecent" },
    responses: ["200", "400", "401", "403", "503"],
    errorCodes: {
      400: ["invalid_request"],
      401: ["unauthenticated"],
      403: ["forbidden"],
      503: ["dependency_unavailable"],
    },
    parameters: ["TenantId"],
  },
  {
    method: "get",
    path: "/v1/admin/commerce/order-work-queue",
    operationId: "listAdminCommerceOrderWorkQueue",
    successSchema: "QueuePage",
    successExamples: {
      continuationFirst: "AdminWorkQueueFirstPage",
      continuationNext: "AdminWorkQueueNextPage",
      outcomes: "AdminWorkQueueOutcomes",
    },
    responses: ["200", "400", "401", "403", "503"],
    errorCodes: {
      400: ["invalid_request"],
      401: ["unauthenticated"],
      403: ["forbidden"],
      503: ["dependency_unavailable"],
    },
    parameters: ["QueueStatus", "MinAgeHours", "MaxAgeHours", "Limit", "Cursor"],
  },
];
const CANDIDATE_ADMIN_WORKSPACE_PARAMETERS = [
  "Cursor",
  "Limit",
  "MaxAgeHours",
  "MinAgeHours",
  "OrderId",
  "OrganizationName",
  "QueueStatus",
  "TenantId",
];
const CANDIDATE_ADMIN_WORKSPACE_SCHEMAS = [
  "FulfillmentStatus",
  "OrderStatus",
  "OrderSummary",
  "Organization",
  "OrganizationPage",
  "Problem",
  "QueuePage",
  "QueueRow",
  "QueueStatus",
  "TenantId",
  "Workspace",
];
const CANDIDATE_ADMIN_WORKSPACE_EXAMPLE_SCHEMAS = {
  OrganizationSearchMixedCase: "OrganizationPage",
  OrderLookupOrganization: "Organization",
  NotFoundProblem: "Problem",
  AdminWorkspaceEmpty: "Workspace",
  AdminWorkspaceRecent: "Workspace",
  AdminWorkQueueFirstPage: "QueuePage",
  AdminWorkQueueNextPage: "QueuePage",
  AdminWorkQueueOutcomes: "QueuePage",
  InvalidRequestProblem: "Problem",
  UnauthenticatedProblem: "Problem",
  ForbiddenProblem: "Problem",
  UnavailableProblem: "Problem",
};
const CANDIDATE_ADMIN_WORKSPACE_RESPONSE_COMPONENTS = {
  400: "ValidationProblem",
  401: "Unauthenticated",
  403: "Forbidden",
  404: "NotFound",
  503: "Unavailable",
};
const CANDIDATE_ADMIN_WORKSPACE_FIXTURES = [
  "candidate-admin-organization-search.json",
  "candidate-admin-order-lookup.json",
  "candidate-admin-order-lookup-no-match.json",
  "candidate-admin-workspace-empty.json",
  "candidate-admin-workspace-recent.json",
  "candidate-admin-work-queue-first.json",
  "candidate-admin-work-queue-next.json",
  "candidate-admin-work-queue-outcomes.json",
  "candidate-admin-problems.json",
];
const CANDIDATE_ADMIN_WORKSPACE_PROBLEMS = [
  ["InvalidRequestProblem", 400, "invalid_request"],
  ["UnauthenticatedProblem", 401, "unauthenticated"],
  ["ForbiddenProblem", 403, "forbidden"],
  ["NotFoundProblem", 404, "not_found"],
  ["UnavailableProblem", 503, "dependency_unavailable"],
];
const CANDIDATE_ORGANIZATION_NAME_PATTERN = "^\\s*\\S[\\s\\S]{0,98}\\S\\s*$";
const CANDIDATE_UTC_DATE_TIME_PATTERN =
  "^[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}(?:\\.[0-9]{1,9})?Z$";
const CANDIDATE_PROBLEM_ALLOWED_FIELDS = ["type", "title", "status", "code", "detail", "instance"];
const CANDIDATE_PROBLEM_TYPE_PREFIX = `${FROZEN_PUBLIC_SERVERS[0].url}/problems/`;
const CANDIDATE_PROBLEM_INSTANCE_PATTERN =
  /^\/v1\/admin\/commerce(?:\/[A-Za-z0-9][A-Za-z0-9._~-]*)+$/u;
const CANDIDATE_UTC_TIMESTAMP_PARTS = /^(\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2})(?:\.(\d{1,9}))?Z$/u;
const EMBEDDED_UUID = /[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}/iu;
const CANDIDATE_UNSAFE_PROBLEM_TEXT =
  /Exception|\bat [A-Z][\w.]+\b|stack trace|inner exception|connection string|secret|password|https?:\/\//iu;

function candidateCompareText(left, right) {
  return left < right ? -1 : left > right ? 1 : 0;
}

function candidateCompareOrganizations(left, right) {
  return (
    candidateCompareText(left.displayName.toLowerCase(), right.displayName.toLowerCase()) ||
    candidateCompareText(left.tenantId, right.tenantId)
  );
}

function candidateUtcInstantNanoseconds(value, label = "UTC timestamp") {
  assert.equal(typeof value, "string", `${label} must be a string`);
  const match = CANDIDATE_UTC_TIMESTAMP_PARTS.exec(value);
  assert.ok(
    match,
    `${label} must be an RFC 3339 UTC timestamp ending in Z with at most nine fractional digits; found ${JSON.stringify(value)}`,
  );
  const wholeMilliseconds = Date.parse(`${match[1]}Z`);
  assert.ok(
    Number.isFinite(wholeMilliseconds),
    `${label} must be a valid UTC date-time; found ${JSON.stringify(value)}`,
  );
  const fractionalNanoseconds = BigInt((match[2] ?? "").padEnd(9, "0"));
  return BigInt(wholeMilliseconds) * 1_000_000n + fractionalNanoseconds;
}

function candidateCompareOrderSummaries(left, right) {
  const leftInstant = candidateUtcInstantNanoseconds(left.createdAt, "order.createdAt");
  const rightInstant = candidateUtcInstantNanoseconds(right.createdAt, "order.createdAt");
  if (leftInstant !== rightInstant) {
    return leftInstant < rightInstant ? 1 : -1;
  }
  return candidateCompareText(left.orderId, right.orderId);
}

function candidateWholeHoursSince(createdAt, pageClock) {
  const ageNanoseconds =
    candidateUtcInstantNanoseconds(pageClock, "pageClock") -
    candidateUtcInstantNanoseconds(createdAt, "order.createdAt");
  const hourNanoseconds = 3_600_000_000_000n;
  const wholeHours =
    ageNanoseconds >= 0n
      ? ageNanoseconds / hourNanoseconds
      : -((-ageNanoseconds + hourNanoseconds - 1n) / hourNanoseconds);
  return Number(wholeHours);
}

function resolveCandidateParameter(document, parameter, label) {
  let current = parameter;
  const seen = new Set();
  while (
    current &&
    typeof current === "object" &&
    !Array.isArray(current) &&
    current.$ref !== undefined
  ) {
    const reference = current.$ref;
    assert.equal(
      typeof reference,
      "string",
      `${label} parameter $ref must be a string; found ${JSON.stringify(reference)}`,
    );
    assert.match(
      reference,
      /^#\//u,
      `${label} parameter $ref ${JSON.stringify(reference)} must resolve inside the validated document`,
    );
    assert.ok(!seen.has(reference), `${label} parameter $ref ${reference} is cyclic`);
    seen.add(reference);
    current = pointerValue(document, reference);
    assert.ok(
      current && typeof current === "object" && !Array.isArray(current),
      `${label} parameter $ref ${reference} does not resolve inside the validated document`,
    );
  }
  assert.ok(
    current && typeof current === "object" && !Array.isArray(current),
    `${label} must be a Parameter Object; found ${JSON.stringify(current)}`,
  );
  return current;
}

function assertPagedCursorBindingDescription(
  description,
  label,
  { filterPattern, positionPatterns },
) {
  assert.equal(typeof description, "string", `${label} must be a string`);
  for (const [pattern, term] of [
    [/\bexact operation\b/iu, "the exact operation"],
    [/\btrusted admin issuer\b/iu, "the trusted admin issuer"],
    [/\bimmutable staff subject\b/iu, "the immutable staff subject"],
    [/\beffective grant scope\b/iu, "the effective grant scope"],
    [filterPattern, "the normalized query or filters"],
    [/\bpage size\b/iu, "the page size"],
    ...positionPatterns.map((pattern) => [pattern, `the sort position pattern ${pattern}`]),
    [/\baltered\b/iu, "altered cursors"],
    [/\bexpired\b/iu, "expired cursors"],
    [/\b400 invalid_request\b/u, "the 400 invalid_request rejection"],
  ]) {
    assert.match(description, pattern, `${label} must document cursor binding to ${term}`);
  }
  for (const [pattern, term] of [
    [/\bcross-operation\b/iu, "cross-operation"],
    [/\bcross-issuer\b/iu, "cross-issuer"],
    [/\bcross-subject\b/iu, "cross-subject"],
  ]) {
    assert.match(description, pattern, `${label} must document ${term} cursor rejection`);
  }
}

function assertSanitizedCandidateProblem(value, label) {
  assert.ok(
    value && typeof value === "object" && !Array.isArray(value),
    `${label} must be a Problem object`,
  );
  for (const key of Object.keys(value)) {
    assert.ok(
      CANDIDATE_PROBLEM_ALLOWED_FIELDS.includes(key),
      `${label} must not include unexpected Problem extension field ${JSON.stringify(key)}`,
    );
  }
  assert.equal(typeof value.detail, "string", `${label} detail must be a bounded string`);
  assert.ok(
    value.detail.length > 0 && value.detail.length <= 1024,
    `${label} detail must be bounded to 1-1024 characters`,
  );
  assert.equal(typeof value.title, "string", `${label} title must be a string`);
  assert.equal(typeof value.code, "string", `${label} code must be a string`);
  assert.ok(
    PROBLEM_CODES.has(value.code),
    `${label} code must be one of the published Problem codes; found ${JSON.stringify(value.code)}`,
  );
  assert.equal(typeof value.type, "string", `${label} type must be a string`);
  const expectedType = `${CANDIDATE_PROBLEM_TYPE_PREFIX}${value.code.replaceAll("_", "-")}`;
  assert.equal(
    value.type,
    expectedType,
    `${label} type must use the public Problem URI ${expectedType}; found ${JSON.stringify(value.type)}`,
  );
  if (Object.hasOwn(value, "instance")) {
    assert.equal(typeof value.instance, "string", `${label} instance must be a string`);
    assert.match(
      value.instance,
      CANDIDATE_PROBLEM_INSTANCE_PATTERN,
      `${label} instance must be a public /v1/admin/commerce path without scheme, authority, query or fragment`,
    );
  }
  for (const [field, fieldValue] of Object.entries(value)) {
    if (typeof fieldValue !== "string") continue;
    assert.equal(
      [...fieldValue].some((character) => {
        const codePoint = character.codePointAt(0) ?? 0;
        return codePoint <= 0x1f || codePoint === 0x7f;
      }),
      false,
      `${label} ${field} must be single-line and sanitized`,
    );
    assert.doesNotMatch(fieldValue, EMBEDDED_UUID, `${label} ${field} must not reveal identifiers`);
  }
  for (const field of ["title", "detail"]) {
    assert.doesNotMatch(
      value[field],
      CANDIDATE_UNSAFE_PROBLEM_TEXT,
      `${label} ${field} must be sanitized without internal diagnostics, secrets or URLs`,
    );
  }
}

export function verifyCommerceAdminWorkspaceCandidate({ root } = {}) {
  assert.equal(
    typeof root,
    "string",
    "verifyCommerceAdminWorkspaceCandidate requires a contracts/commerce root path",
  );
  const http = path.join(root, "http/v1");
  const examples = path.join(root, "examples/v1");
  const candidate = parse(fs.readFileSync(path.join(http, CANDIDATE_ADMIN_WORKSPACE_FILE), "utf8"));
  const liveAdmin = parse(fs.readFileSync(path.join(http, "admin.openapi.yaml"), "utf8"));
  const liveCustomer = parse(fs.readFileSync(path.join(http, "customer.openapi.yaml"), "utf8"));
  const liveTopology = parseTopologyJson(
    fs.readFileSync(path.join(http, "edge-topology.json"), "utf8"),
  );

  assert.equal(candidate.openapi, "3.1.0", "candidate OpenAPI must use 3.1.0");
  assert.equal(
    candidate.info?.version,
    "1.0.0-candidate.1",
    `candidate info.version must be 1.0.0-candidate.1; found ${JSON.stringify(candidate.info?.version)}`,
  );
  assert.match(
    typeof candidate.info?.title === "string" ? candidate.info.title : "",
    /candidate/iu,
    "candidate info.title must identify the contract candidate",
  );
  const candidateDescription =
    typeof candidate.info?.description === "string" ? candidate.info.description : "";
  assert.match(
    candidateDescription,
    /not mounted/u,
    "candidate info.description must state that the candidate is not mounted by the live gateway",
  );
  assert.match(
    candidateDescription,
    /primary staff grant/u,
    "candidate info.description must document the primary staff grant behavior",
  );
  assert.match(
    candidateDescription,
    /bounded discovery exception/u,
    "candidate info.description must document the bounded discovery exception",
  );
  assert.match(
    candidateDescription,
    /existing four/u,
    "candidate info.description must document the tenant-grant behavior for the existing routes",
  );
  assertPagedCursorBindingDescription(candidateDescription, "candidate info.description", {
    filterPattern: /\bnormalized query or filters\b/iu,
    positionPatterns: [
      /\bname sort position\b/iu,
      /\bfirst-page reference clock\b/iu,
      /\border position\b/iu,
    ],
  });
  assert.deepEqual(
    candidate.security,
    [{ bearerAuth: [] }],
    "candidate document security must require exactly bearerAuth",
  );
  assertNoWebhooks(candidate, "candidate");
  assertLocalReferenceBoundary(candidate, "candidate");
  assertFrozenEdgeOrigin(candidate, "candidate");
  assertBearerAuthScheme(candidate, "candidate");
  assert.ok(
    candidate.components?.schemas?.Problem,
    "candidate must define components.schemas.Problem before mounted examples are checked",
  );

  const candidateOperations = operationsOf(candidate, "candidate");
  const liveOperationIds = new Set(
    [...operationsOf(liveAdmin, "admin"), ...operationsOf(liveCustomer, "customer")].map(
      ({ operation }) => operation.operationId,
    ),
  );
  const livePaths = new Set([
    ...Object.keys(liveAdmin.paths ?? {}),
    ...Object.keys(liveCustomer.paths ?? {}),
  ]);
  const candidateOperationIds = candidateOperations.map(({ operation }) => operation.operationId);
  assert.equal(
    new Set(candidateOperationIds).size,
    candidateOperationIds.length,
    "candidate operationIds are unique",
  );
  for (const operationId of candidateOperationIds)
    assert.equal(
      liveOperationIds.has(operationId),
      false,
      `candidate operationId ${operationId} must not collide with a live public operationId`,
    );

  for (const { method, route, operation } of candidateOperations) {
    const operationLabel = `candidate operation ${operation.operationId} (${method.toUpperCase()} ${route})`;
    assert.equal(
      method,
      "get",
      `${operationLabel} must be GET; all four new candidate operations are read-only GETs`,
    );
    assert.match(
      route,
      /^\/v1\/admin\/commerce\//u,
      `candidate path ${route} is outside the /v1/admin/commerce scope`,
    );
    const expected = CANDIDATE_ADMIN_WORKSPACE_OPERATIONS.find((entry) => entry.path === route);
    assert.ok(
      expected,
      `candidate path ${method.toUpperCase()} ${route} is outside the approved four-GET Admin v1 candidate scope`,
    );
    assert.equal(
      operation.operationId,
      expected.operationId,
      `${operationLabel} must keep the approved operationId ${expected.operationId}; found ${JSON.stringify(operation.operationId)}`,
    );
    assert.equal(
      livePaths.has(route),
      false,
      `candidate path ${route} must not be mounted in a live public OpenAPI document`,
    );
    assert.equal(
      liveTopology.routes.some(
        (liveRoute) => liveRoute.path === route || liveRoute.operationId === operation.operationId,
      ),
      false,
      `candidate operation ${operation.operationId} must not appear in live edge-topology.json routes`,
    );
  }
  assert.equal(
    candidateOperations.length,
    CANDIDATE_ADMIN_WORKSPACE_OPERATIONS.length,
    `candidate must expose exactly ${CANDIDATE_ADMIN_WORKSPACE_OPERATIONS.length} GET operations; found ${candidateOperations.length}`,
  );
  for (const expected of CANDIDATE_ADMIN_WORKSPACE_OPERATIONS) {
    const pathItem = candidate.paths?.[expected.path];
    assert.ok(
      pathItem && typeof pathItem === "object" && !Array.isArray(pathItem),
      `candidate path ${expected.path} must exist`,
    );
    const operation = pathItem[expected.method];
    assert.ok(
      operation,
      `candidate operation ${expected.operationId} must be GET ${expected.path}`,
    );
    const operationLabel = `candidate operation ${expected.operationId} (GET ${expected.path})`;
    assert.equal(
      Object.hasOwn(pathItem, "parameters"),
      false,
      `${operationLabel} must not inherit Path Item parameters; declare every effective parameter on the operation (found ${JSON.stringify(pathItem.parameters)})`,
    );
    assert.equal(operation.operationId, expected.operationId, `${operationLabel} operationId`);
    assert.equal(
      operation["x-required-permission"],
      "CommerceOrdersRead",
      `${operationLabel} must require CommerceOrdersRead`,
    );
    assert.ok(
      Array.isArray(operation.tags) && operation.tags.length > 0,
      `${operationLabel} must declare a tag`,
    );
    if (expected.operationId === "searchAdminCommerceOrganizations") {
      assertPagedCursorBindingDescription(operation.description, `${operationLabel} description`, {
        filterPattern: /\bnormalized trimmed query\b/iu,
        positionPatterns: [/\bname sort position\b/iu],
      });
    }
    if (expected.operationId === "resolveAdminCommerceOrder") {
      assert.match(
        operation.description,
        /\bidentical sanitized 404 not_found\b/iu,
        `${operationLabel} description must document the identical sanitized 404 for unknown and out-of-scope orders`,
      );
    }
    if (expected.operationId === "listAdminCommerceOrderWorkQueue") {
      assertPagedCursorBindingDescription(operation.description, `${operationLabel} description`, {
        filterPattern: /\bnormalized filters\b/iu,
        positionPatterns: [/\bfirst-page reference clock\b/iu, /\border position\b/iu],
      });
      assert.match(
        operation.description,
        /minAgeHours\s*<=\s*maxAgeHours/u,
        `${operationLabel} description must document minAgeHours <= maxAgeHours`,
      );
      assert.match(
        operation.description,
        /minAgeHours\s*>\s*maxAgeHours[\s\S]*400 invalid_request/u,
        `${operationLabel} description must state minAgeHours > maxAgeHours returns 400 invalid_request`,
      );
    }
    assertNoOperationCallbacks(operationLabel, operation);
    if (Object.hasOwn(operation, "security")) {
      assert.deepEqual(
        operation.security,
        [{ bearerAuth: [] }],
        `${operationLabel} must require exactly bearerAuth when it declares operation security`,
      );
    }

    const parameterRefs = (operation.parameters ?? []).map((parameter) => parameter.$ref);
    const expectedRefs = expected.parameters.map(
      (parameter) => `#/components/parameters/${parameter}`,
    );
    assert.deepEqual(
      parameterRefs,
      expectedRefs,
      `${operationLabel} parameters must be exactly ${JSON.stringify(expectedRefs)}; found ${JSON.stringify(parameterRefs)}`,
    );
    const effectiveParameters = (operation.parameters ?? []).map((parameter, index) =>
      resolveCandidateParameter(candidate, parameter, `${operationLabel} parameter ${index}`),
    );
    const effectiveParameterKeys = effectiveParameters.map(
      (parameter) => `${parameter.in}:${parameter.name}`,
    );
    assert.equal(
      new Set(effectiveParameterKeys).size,
      effectiveParameterKeys.length,
      `${operationLabel} effective parameters must have unique name and location pairs`,
    );

    const declaredStatuses = Object.keys(operation.responses ?? {}).sort();
    const expectedStatuses = [...expected.responses].sort();
    assert.deepEqual(
      declaredStatuses,
      expectedStatuses,
      `${operationLabel} responses must be exactly ${JSON.stringify(expectedStatuses)}; found ${JSON.stringify(declaredStatuses)}`,
    );

    const success = resolveResponseObject(
      candidate,
      operation.responses["200"],
      `${operationLabel} 200 success response`,
    );
    assert.deepEqual(
      Object.keys(success.content ?? {}),
      ["application/json"],
      `${operationLabel} 200 success content must be exactly application/json`,
    );
    assert.equal(
      success.content["application/json"]?.schema?.$ref,
      `#/components/schemas/${expected.successSchema}`,
      `${operationLabel} 200 success schema must reference ${expected.successSchema}`,
    );
    const successExamples = success.content["application/json"]?.examples;
    assert.ok(
      successExamples && typeof successExamples === "object" && !Array.isArray(successExamples),
      `${operationLabel} 200 success response must mount examples`,
    );
    assert.deepEqual(
      Object.keys(successExamples).sort(),
      Object.keys(expected.successExamples).sort(),
      `${operationLabel} 200 success example slots must be exactly ${JSON.stringify(Object.keys(expected.successExamples).sort())}`,
    );
    for (const [slot, exampleName] of Object.entries(expected.successExamples)) {
      assert.equal(
        successExamples[slot]?.$ref,
        `#/components/examples/${exampleName}`,
        `${operationLabel} 200 example ${slot} must reference ${exampleName}`,
      );
    }

    for (const [status, codes] of Object.entries(expected.errorCodes)) {
      const mountedResponse = operation.responses?.[status];
      assert.equal(
        mountedResponse?.$ref,
        `#/components/responses/${CANDIDATE_ADMIN_WORKSPACE_RESPONSE_COMPONENTS[status]}`,
        `${operationLabel} Problem response ${status} must mount its frozen response component`,
      );
      const response = resolveResponseObject(
        candidate,
        mountedResponse,
        `${operationLabel} Problem response ${status}`,
      );
      assert.deepEqual(
        Object.keys(response.content ?? {}),
        ["application/problem+json"],
        `${operationLabel} Problem response ${status} content must be exactly application/problem+json`,
      );
      const media = response.content["application/problem+json"];
      assert.equal(
        media?.schema?.$ref,
        "#/components/schemas/Problem",
        `${operationLabel} Problem response ${status} must mount the Problem schema`,
      );
      const problemExamples = media?.examples;
      assert.ok(
        problemExamples &&
          typeof problemExamples === "object" &&
          !Array.isArray(problemExamples) &&
          Object.keys(problemExamples).length > 0,
        `${operationLabel} Problem response ${status} must mount at least one example`,
      );
      const mountedCodes = new Set();
      for (const [slot, example] of Object.entries(problemExamples)) {
        const label = `${operationLabel} Problem response ${status} example ${slot}`;
        const value = resolveExampleValue(candidate, example, label);
        assert.ok(
          value !== null && typeof value === "object" && !Array.isArray(value),
          `${label} value must be a Problem object`,
        );
        assert.equal(
          value.status,
          Number(status),
          `${label} status must equal the mounted response status ${status}; found ${JSON.stringify(value.status)}`,
        );
        assert.equal(typeof value.code, "string", `${label} code must be a string`);
        assertMatches(candidate, candidate.components?.schemas?.Problem, value, label);
        assertSanitizedCandidateProblem(value, label);
        mountedCodes.add(value.code);
      }
      const expectedCodes = [...new Set(codes)].sort();
      assert.deepEqual(
        [...mountedCodes].sort(),
        expectedCodes,
        `${operationLabel} Problem response ${status} must advertise exactly ${JSON.stringify(expectedCodes)}; mounted ${JSON.stringify([...mountedCodes].sort())}`,
      );
    }
  }

  assert.deepEqual(
    Object.keys(candidate.components?.responses ?? {}).sort(),
    [...new Set(Object.values(CANDIDATE_ADMIN_WORKSPACE_RESPONSE_COMPONENTS))].sort(),
    "candidate response components must be exactly the reachable Problem responses",
  );
  const parameters = candidate.components?.parameters ?? {};
  assert.deepEqual(
    Object.keys(parameters).sort(),
    CANDIDATE_ADMIN_WORKSPACE_PARAMETERS,
    `candidate parameters must be exactly ${JSON.stringify(CANDIDATE_ADMIN_WORKSPACE_PARAMETERS)}; found ${JSON.stringify(Object.keys(parameters).sort())}`,
  );
  for (const parameterName of ["TenantId", "OrderId"]) {
    assert.deepEqual(
      parameters[parameterName],
      liveAdmin.components?.parameters?.[parameterName],
      `candidate parameter ${parameterName} must match live admin ${parameterName} exactly`,
    );
  }
  const limitParameter = parameters.Limit;
  assert.equal(limitParameter?.name, "limit", "candidate Limit parameter name");
  assert.equal(limitParameter?.in, "query", "candidate Limit parameter location");
  assert.equal(
    limitParameter?.required ?? false,
    false,
    "candidate Limit parameter must be optional",
  );
  assert.equal(
    limitParameter?.schema?.type,
    "integer",
    "candidate Limit parameter schema type must be integer",
  );
  const limitSchema = limitParameter?.schema;
  assert.equal(
    limitSchema?.minimum,
    1,
    `candidate limit minimum must be 1; found ${JSON.stringify(limitSchema?.minimum)}`,
  );
  assert.equal(
    limitSchema?.maximum,
    100,
    `candidate limit maximum must be 100; found ${JSON.stringify(limitSchema?.maximum)}`,
  );
  assert.equal(
    limitSchema?.default,
    25,
    `candidate limit default must be 25; found ${JSON.stringify(limitSchema?.default)}`,
  );
  const cursorParameter = parameters.Cursor;
  assert.equal(cursorParameter?.name, "cursor", "candidate Cursor parameter name");
  assert.equal(cursorParameter?.in, "query", "candidate Cursor parameter location");
  assert.equal(
    cursorParameter?.required ?? false,
    false,
    "candidate Cursor parameter must be optional",
  );
  assert.equal(
    cursorParameter?.schema?.type,
    "string",
    "candidate Cursor parameter schema type must be string",
  );
  const cursorSchema = cursorParameter?.schema;
  assert.equal(
    cursorSchema?.minLength,
    1,
    `candidate cursor minLength must be 1; found ${JSON.stringify(cursorSchema?.minLength)}`,
  );
  assert.equal(
    cursorSchema?.maxLength,
    512,
    `candidate cursor maxLength must be 512; found ${JSON.stringify(cursorSchema?.maxLength)}`,
  );
  const organizationNameParameter = parameters.OrganizationName;
  assert.equal(
    organizationNameParameter?.name,
    "name",
    "candidate OrganizationName parameter name",
  );
  assert.equal(
    organizationNameParameter?.in,
    "query",
    "candidate OrganizationName parameter location",
  );
  assert.equal(
    organizationNameParameter?.required,
    true,
    "candidate OrganizationName parameter must be required",
  );
  assert.equal(
    organizationNameParameter?.schema?.type,
    "string",
    "candidate OrganizationName schema type must be string",
  );
  assert.equal(
    organizationNameParameter?.schema?.minLength,
    2,
    `candidate name minLength must be 2; found ${JSON.stringify(organizationNameParameter?.schema?.minLength)}`,
  );
  assert.equal(
    organizationNameParameter?.schema?.maxLength,
    100,
    `candidate name maxLength must be 100; found ${JSON.stringify(organizationNameParameter?.schema?.maxLength)}`,
  );
  assert.equal(
    organizationNameParameter?.schema?.pattern,
    CANDIDATE_ORGANIZATION_NAME_PATTERN,
    `candidate OrganizationName schema pattern must enforce trimmed 2-100 characters; found ${JSON.stringify(organizationNameParameter?.schema?.pattern)}`,
  );
  assert.ok(
    schemaErrors(organizationNameParameter.schema, " a ", "$", new Set(), candidate).length > 0,
    "candidate OrganizationName schema must reject a space-padded one-character name",
  );
  assert.deepEqual(
    schemaErrors(organizationNameParameter.schema, " ab ", "$", new Set(), candidate),
    [],
    "candidate OrganizationName schema must accept a two-character name with surrounding whitespace",
  );
  const queueStatusParameter = parameters.QueueStatus;
  assert.equal(queueStatusParameter?.name, "status", "candidate QueueStatus parameter name");
  assert.equal(queueStatusParameter?.in, "query", "candidate QueueStatus parameter location");
  assert.equal(
    queueStatusParameter?.required ?? false,
    false,
    "candidate QueueStatus parameter must be optional",
  );
  assert.equal(
    queueStatusParameter?.schema?.$ref,
    "#/components/schemas/QueueStatus",
    "candidate QueueStatus parameter must reference QueueStatus",
  );
  for (const [component, name, otherBound] of [
    ["MinAgeHours", "minAgeHours", "maxAgeHours"],
    ["MaxAgeHours", "maxAgeHours", "minAgeHours"],
  ]) {
    const parameter = parameters[component];
    assert.equal(parameter?.name, name, `candidate ${component} parameter name`);
    assert.equal(parameter?.in, "query", `candidate ${component} parameter location`);
    assert.equal(
      parameter?.required ?? false,
      false,
      `candidate ${component} parameter must be optional`,
    );
    assert.equal(
      parameter?.schema?.type,
      "integer",
      `candidate ${component} schema type must be integer`,
    );
    assert.equal(
      parameter?.schema?.minimum,
      0,
      `candidate ${name} minimum must be 0; found ${JSON.stringify(parameter?.schema?.minimum)}`,
    );
    assert.equal(
      parameter?.schema?.maximum,
      8760,
      `candidate ${name} maximum must be 8760; found ${JSON.stringify(parameter?.schema?.maximum)}`,
    );
    assert.match(
      parameter?.description ?? "",
      /\b400 invalid_request\b/u,
      `candidate ${component} description must document its inverted-bound 400 invalid_request rejection`,
    );
    assert.match(
      parameter?.description ?? "",
      new RegExp(`\\b${otherBound}\\b`, "u"),
      `candidate ${component} description must reference ${otherBound}`,
    );
  }

  const schemas = candidate.components?.schemas ?? {};
  assert.deepEqual(
    Object.keys(schemas).sort(),
    CANDIDATE_ADMIN_WORKSPACE_SCHEMAS,
    `candidate schemas must be exactly ${JSON.stringify(CANDIDATE_ADMIN_WORKSPACE_SCHEMAS)}; found ${JSON.stringify(Object.keys(schemas).sort())}`,
  );
  assert.deepEqual(
    schemas.TenantId,
    liveAdmin.components?.schemas?.TenantId,
    "candidate TenantId must match live admin TenantId schema exactly",
  );
  assert.equal(schemas.OrderStatus?.type, "string", "candidate OrderStatus must be a string enum");
  assert.deepEqual(
    schemas.OrderStatus?.enum,
    liveAdmin.components?.schemas?.OrderStatus?.enum,
    "candidate OrderStatus enum must match live admin OrderStatus",
  );
  assert.deepEqual(
    schemas.FulfillmentStatus?.enum,
    liveAdmin.components?.schemas?.Fulfillment?.properties?.status?.enum,
    "candidate FulfillmentStatus enum must match live admin fulfillment status enum",
  );
  assert.deepEqual(
    schemas.Problem,
    liveAdmin.components?.schemas?.Problem,
    "candidate Problem must match live admin Problem schema exactly",
  );

  function assertClosedCandidateObject(schema, required, properties, label) {
    assert.ok(
      schema && typeof schema === "object" && !Array.isArray(schema),
      `${label} schema must exist`,
    );
    assert.equal(schema.type, "object", `${label} must be an object schema`);
    assert.equal(
      schema.additionalProperties,
      false,
      `${label} must reject unknown properties with additionalProperties false`,
    );
    assert.deepEqual(
      [...(schema.required ?? [])].sort(),
      [...required].sort(),
      `${label} required properties must be exactly ${JSON.stringify(required)}; found ${JSON.stringify(schema.required)}`,
    );
    assert.deepEqual(
      Object.keys(schema.properties ?? {}).sort(),
      [...properties].sort(),
      `${label} properties must be exactly ${JSON.stringify(properties)}; found ${JSON.stringify(Object.keys(schema.properties ?? {}).sort())}`,
    );
  }

  function assertCandidateUuidSchema(schema, label) {
    assert.equal(schema?.type, "string", `${label} must be a string UUID`);
    assert.equal(schema?.format, "uuid", `${label} must declare format uuid`);
    assert.equal(
      schema?.pattern,
      "^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$",
      `${label} must enforce lowercase canonical UUIDs`,
    );
  }

  function assertCandidateNullableUuid(schema, label) {
    assert.ok(
      Array.isArray(schema?.oneOf) && schema.oneOf.length === 2,
      `${label} must be UUID or null`,
    );
    const uuidBranch = schema.oneOf.find((branch) => branch?.type === "string");
    const nullBranch = schema.oneOf.find((branch) => branch?.type === "null");
    assert.ok(
      uuidBranch && nullBranch,
      `${label} must declare one UUID branch and one null branch`,
    );
    assertCandidateUuidSchema(uuidBranch, `${label} UUID branch`);
  }

  assertClosedCandidateObject(
    schemas.Organization,
    ["tenantId", "displayName"],
    ["tenantId", "displayName"],
    "candidate Organization",
  );
  assert.equal(
    schemas.Organization.properties.tenantId?.$ref,
    "#/components/schemas/TenantId",
    "candidate Organization.tenantId must reference TenantId",
  );
  assert.equal(
    schemas.Organization.properties.displayName?.type,
    "string",
    "candidate Organization.displayName must be a string",
  );
  assert.equal(
    schemas.Organization.properties.displayName?.minLength,
    1,
    "candidate Organization.displayName must be nonempty",
  );
  assertClosedCandidateObject(
    schemas.OrganizationPage,
    ["items", "nextCursor"],
    ["items", "nextCursor"],
    "candidate OrganizationPage",
  );
  assert.equal(
    schemas.OrganizationPage.properties.items?.type,
    "array",
    "candidate OrganizationPage.items must be an array",
  );
  assert.equal(
    schemas.OrganizationPage.properties.items?.maxItems,
    100,
    "candidate OrganizationPage.items maxItems must be 100",
  );
  assert.equal(
    schemas.OrganizationPage.properties.items?.items?.$ref,
    "#/components/schemas/Organization",
    "candidate OrganizationPage.items must contain Organization",
  );
  assertClosedCandidateObject(
    schemas.OrderSummary,
    ["orderId", "subscriptionId", "status", "createdAt", "fulfillmentStatus"],
    ["orderId", "subscriptionId", "status", "createdAt", "fulfillmentStatus"],
    "candidate OrderSummary",
  );
  assertCandidateUuidSchema(
    schemas.OrderSummary.properties.orderId,
    "candidate OrderSummary.orderId",
  );
  assertCandidateNullableUuid(
    schemas.OrderSummary.properties.subscriptionId,
    "candidate OrderSummary.subscriptionId",
  );
  assert.equal(
    schemas.OrderSummary.properties.status?.$ref,
    "#/components/schemas/OrderStatus",
    "candidate OrderSummary.status must reference OrderStatus",
  );
  assert.equal(
    schemas.OrderSummary.properties.createdAt?.format,
    "date-time",
    "candidate OrderSummary.createdAt must be a date-time",
  );
  assert.equal(
    schemas.OrderSummary.properties.createdAt?.pattern,
    CANDIDATE_UTC_DATE_TIME_PATTERN,
    `candidate OrderSummary.createdAt must enforce RFC 3339 UTC timestamps ending in Z with pattern ${CANDIDATE_UTC_DATE_TIME_PATTERN}; found ${JSON.stringify(schemas.OrderSummary.properties.createdAt?.pattern)}`,
  );
  assert.match(
    schemas.OrderSummary.properties.createdAt?.description ?? "",
    /\bUTC\b[\s\S]*\bZ\b/u,
    "candidate OrderSummary.createdAt description must state RFC 3339 UTC ending in Z",
  );
  assert.deepEqual(
    schemaErrors(
      schemas.OrderSummary.properties.createdAt,
      "2026-11-23T19:30:00Z",
      "$",
      new Set(),
      candidate,
    ),
    [],
    "candidate OrderSummary.createdAt schema must accept a UTC Z timestamp",
  );
  assert.ok(
    schemaErrors(
      schemas.OrderSummary.properties.createdAt,
      "2026-11-23T20:30:00+01:00",
      "$",
      new Set(),
      candidate,
    ).length > 0,
    "candidate OrderSummary.createdAt schema must reject non-UTC offsets",
  );
  assert.ok(
    Array.isArray(schemas.OrderSummary.properties.fulfillmentStatus?.oneOf) &&
      schemas.OrderSummary.properties.fulfillmentStatus.oneOf.length === 2 &&
      schemas.OrderSummary.properties.fulfillmentStatus.oneOf.some(
        (branch) => branch?.$ref === "#/components/schemas/FulfillmentStatus",
      ) &&
      schemas.OrderSummary.properties.fulfillmentStatus.oneOf.some(
        (branch) => branch?.type === "null",
      ),
    "candidate OrderSummary.fulfillmentStatus must be FulfillmentStatus or null",
  );
  assert.equal(schemas.QueueStatus?.type, "string", "candidate QueueStatus must be a string enum");
  assert.deepEqual(
    schemas.QueueStatus?.enum,
    ["awaiting_approval", "paid_not_ready", "activation_failed"],
    "candidate QueueStatus enum must contain the three approved queue states",
  );
  assertClosedCandidateObject(
    schemas.QueueRow,
    ["organization", "order", "queueStatus"],
    ["organization", "order", "queueStatus"],
    "candidate QueueRow",
  );
  assert.equal(
    schemas.QueueRow.properties.organization?.$ref,
    "#/components/schemas/Organization",
    "candidate QueueRow.organization must reference Organization",
  );
  assert.equal(
    schemas.QueueRow.properties.order?.$ref,
    "#/components/schemas/OrderSummary",
    "candidate QueueRow.order must reference OrderSummary",
  );
  assert.equal(
    schemas.QueueRow.properties.queueStatus?.$ref,
    "#/components/schemas/QueueStatus",
    "candidate QueueRow.queueStatus must reference QueueStatus",
  );
  assertClosedCandidateObject(
    schemas.QueuePage,
    ["items", "nextCursor"],
    ["items", "nextCursor"],
    "candidate QueuePage",
  );
  assert.equal(
    schemas.QueuePage.properties.items?.maxItems,
    100,
    "candidate QueuePage.items maxItems must be 100",
  );
  assert.equal(
    schemas.QueuePage.properties.items?.items?.$ref,
    "#/components/schemas/QueueRow",
    "candidate QueuePage.items must contain QueueRow",
  );
  for (const pageSchema of [schemas.OrganizationPage, schemas.QueuePage]) {
    const nextCursor = pageSchema.properties.nextCursor;
    assert.ok(
      Array.isArray(nextCursor?.oneOf) &&
        nextCursor.oneOf.some(
          (branch) =>
            branch?.type === "string" && branch.minLength === 1 && branch.maxLength === 512,
        ) &&
        nextCursor.oneOf.some((branch) => branch?.type === "null"),
      "candidate page nextCursor must be a string of 1-512 characters or null",
    );
  }
  assertClosedCandidateObject(
    schemas.Workspace,
    ["organization", "recentOrders"],
    ["organization", "recentOrders"],
    "candidate Workspace",
  );
  assert.equal(
    schemas.Workspace.properties.organization?.$ref,
    "#/components/schemas/Organization",
    "candidate Workspace.organization must reference Organization",
  );
  assert.equal(
    schemas.Workspace.properties.recentOrders?.maxItems,
    10,
    `candidate recentOrders maxItems must be 10; found ${JSON.stringify(schemas.Workspace.properties.recentOrders?.maxItems)}`,
  );
  assert.equal(
    schemas.Workspace.properties.recentOrders?.items?.$ref,
    "#/components/schemas/OrderSummary",
    "candidate Workspace.recentOrders must contain OrderSummary",
  );
  const candidatePropertyNames = collectPropertyNames({
    Organization: schemas.Organization,
    OrganizationPage: schemas.OrganizationPage,
    OrderSummary: schemas.OrderSummary,
    QueuePage: schemas.QueuePage,
    QueueRow: schemas.QueueRow,
    QueueStatus: schemas.QueueStatus,
    Workspace: schemas.Workspace,
  });
  for (const forbidden of [
    "approval",
    "audit",
    "actorId",
    "checkoutUrl",
    "connectionString",
    "desiredRevision",
    "evidenceReference",
    "license",
    "payment",
    "provider",
    "secretReference",
    "total",
  ]) {
    assert.equal(
      candidatePropertyNames.has(forbidden),
      false,
      `candidate summary schemas must not expose ${forbidden}`,
    );
  }

  const candidateExamples = candidate.components?.examples ?? {};
  assert.deepEqual(
    Object.keys(candidateExamples).sort(),
    Object.keys(CANDIDATE_ADMIN_WORKSPACE_EXAMPLE_SCHEMAS).sort(),
    `candidate OpenAPI examples must be exactly ${JSON.stringify(Object.keys(CANDIDATE_ADMIN_WORKSPACE_EXAMPLE_SCHEMAS).sort())}; found ${JSON.stringify(Object.keys(candidateExamples).sort())}`,
  );
  const exampleValues = new Map();
  for (const [exampleName, schemaName] of Object.entries(
    CANDIDATE_ADMIN_WORKSPACE_EXAMPLE_SCHEMAS,
  )) {
    const example = candidateExamples[exampleName];
    assert.ok(
      example && typeof example === "object" && !Array.isArray(example),
      `candidate example ${exampleName} must be an Example Object`,
    );
    assert.equal(
      Object.hasOwn(example, "externalValue"),
      false,
      `candidate example ${exampleName} must not use externalValue`,
    );
    assert.ok(
      Object.hasOwn(example, "value"),
      `candidate example ${exampleName} must mount an inline value`,
    );
    assertMatches(
      candidate,
      { $ref: `#/components/schemas/${schemaName}` },
      example.value,
      `candidate example ${exampleName}`,
    );
    if (schemaName === "Problem") {
      assertSanitizedCandidateProblem(example.value, `candidate example ${exampleName}`);
      assert.equal(
        PROBLEM_CODES.get(example.value.code),
        example.value.status,
        `candidate example ${exampleName} status must match code ${example.value.code}`,
      );
    }
    exampleValues.set(exampleName, example.value);
  }

  const candidateFixtureFiles = fs
    .readdirSync(examples)
    .filter((file) => file.startsWith("candidate-") && file.endsWith(".json"))
    .sort();
  const missingCandidateFixtures = CANDIDATE_ADMIN_WORKSPACE_FIXTURES.filter(
    (file) => !candidateFixtureFiles.includes(file),
  );
  const unexpectedCandidateFixtures = candidateFixtureFiles.filter(
    (file) => !CANDIDATE_ADMIN_WORKSPACE_FIXTURES.includes(file),
  );
  assert.deepEqual(
    [missingCandidateFixtures, unexpectedCandidateFixtures],
    [[], []],
    `candidate fixtures must be exactly ${JSON.stringify(CANDIDATE_ADMIN_WORKSPACE_FIXTURES)}; missing ${JSON.stringify(missingCandidateFixtures)}, unexpected ${JSON.stringify(unexpectedCandidateFixtures)}`,
  );

  function readCandidateFixture(file) {
    const value = JSON.parse(fs.readFileSync(path.join(examples, file), "utf8"));
    assert.ok(
      value && typeof value === "object" && !Array.isArray(value),
      `candidate fixture ${file} must be a JSON object`,
    );
    return value;
  }

  const searchFixture = readCandidateFixture("candidate-admin-organization-search.json");
  assert.equal(
    searchFixture.kind,
    "candidateOrganizationSearch",
    "candidate search fixture kind must be candidateOrganizationSearch",
  );
  assert.deepEqual(
    Object.keys(searchFixture).sort(),
    ["kind", "page", "request"],
    "candidate search fixture fields",
  );
  assert.deepEqual(
    Object.keys(searchFixture.request ?? {}).sort(),
    ["name"],
    "candidate search fixture request must carry only the name query",
  );
  const searchName = searchFixture.request.name;
  assert.equal(typeof searchName, "string", "candidate search fixture name must be a string");
  assert.equal(
    searchName,
    searchName.trim(),
    "candidate search fixture request name must be trimmed",
  );
  assert.ok(
    searchName.length >= 2 && searchName.length <= 100,
    "candidate search fixture request name must be 2-100 characters",
  );
  assert.notEqual(
    searchName,
    searchName.toLowerCase(),
    "candidate search fixture request name must exercise a mixed-case query",
  );
  assert.equal(
    searchName.toLowerCase(),
    "example",
    "candidate search fixture request name must be eXaMpLe",
  );
  assertMatches(
    candidate,
    { $ref: "#/components/schemas/OrganizationPage" },
    searchFixture.page,
    "candidate search fixture page",
  );
  assert.deepEqual(
    searchFixture.page,
    exampleValues.get("OrganizationSearchMixedCase"),
    "candidate search fixture must match the OrganizationSearchMixedCase OpenAPI example",
  );
  const organizations = searchFixture.page.items;
  assert.equal(
    organizations.length,
    2,
    "candidate search example must return both matching organizations",
  );
  assert.deepEqual(
    organizations.map(({ displayName }) => displayName).sort(),
    ["Example North", "Example South"],
    "candidate search example must identify both Example North and Example South",
  );
  assert.equal(
    new Set(organizations.map(({ tenantId }) => tenantId)).size,
    2,
    "candidate search example organizations must have distinct canonical UUIDs",
  );
  for (const organization of organizations) {
    assert.equal(
      UUID.test(organization.tenantId),
      true,
      `candidate search example tenantId ${JSON.stringify(organization.tenantId)} must be a lowercase canonical UUID`,
    );
    assert.ok(
      organization.displayName.toLowerCase().includes(searchName.toLowerCase()),
      `candidate search example ${organization.displayName} must match the mixed-case query`,
    );
  }
  assert.deepEqual(
    organizations,
    [...organizations].sort(candidateCompareOrganizations),
    "candidate search example must sort case-insensitively by displayName ascending, then tenantId ascending",
  );
  assert.equal(
    searchFixture.page.nextCursor,
    null,
    "candidate search example nextCursor must be null",
  );
  const exampleNorth = organizations.find(({ displayName }) => displayName === "Example North");
  const exampleSouth = organizations.find(({ displayName }) => displayName === "Example South");
  assert.ok(exampleNorth && exampleSouth, "candidate search example defines both organizations");

  const emptyWorkspace = readCandidateFixture("candidate-admin-workspace-empty.json");
  assert.equal(emptyWorkspace.kind, "candidateWorkspace", "candidate empty workspace fixture kind");
  assert.deepEqual(
    Object.keys(emptyWorkspace).sort(),
    ["kind", "request", "response"],
    "candidate empty workspace fixture fields",
  );
  assert.deepEqual(
    emptyWorkspace.request,
    { tenantId: exampleSouth.tenantId },
    "candidate empty workspace example must target Example South",
  );
  assertMatches(
    candidate,
    { $ref: "#/components/schemas/Workspace" },
    emptyWorkspace.response,
    "candidate empty workspace fixture response",
  );
  assert.deepEqual(
    emptyWorkspace.response,
    { organization: exampleSouth, recentOrders: [] },
    "candidate empty workspace must return Example South with an empty recent-order list",
  );
  assert.deepEqual(
    emptyWorkspace.response,
    exampleValues.get("AdminWorkspaceEmpty"),
    "candidate empty workspace fixture must match the AdminWorkspaceEmpty OpenAPI example",
  );

  const recentWorkspace = readCandidateFixture("candidate-admin-workspace-recent.json");
  assert.equal(
    recentWorkspace.kind,
    "candidateWorkspace",
    "candidate recent workspace fixture kind",
  );
  assert.deepEqual(
    Object.keys(recentWorkspace).sort(),
    ["kind", "request", "response"],
    "candidate recent workspace fixture fields",
  );
  assert.deepEqual(
    recentWorkspace.request,
    { tenantId: exampleNorth.tenantId },
    "candidate recent workspace example must target Example North",
  );
  assertMatches(
    candidate,
    { $ref: "#/components/schemas/Workspace" },
    recentWorkspace.response,
    "candidate recent workspace fixture response",
  );
  assert.deepEqual(
    recentWorkspace.response.organization,
    exampleNorth,
    "candidate recent workspace must return Example North",
  );
  assert.deepEqual(
    recentWorkspace.response,
    exampleValues.get("AdminWorkspaceRecent"),
    "candidate recent workspace fixture must match the AdminWorkspaceRecent OpenAPI example",
  );
  const recentOrders = recentWorkspace.response.recentOrders;
  assert.ok(
    Array.isArray(recentOrders) && recentOrders.length > 0 && recentOrders.length <= 10,
    "candidate recent workspace must contain 1-10 recent order summaries",
  );
  assert.equal(
    new Set(recentOrders.map(({ orderId }) => orderId)).size,
    recentOrders.length,
    "candidate workspace recent order IDs must be unique",
  );
  assert.deepEqual(
    recentOrders,
    [...recentOrders].sort(candidateCompareOrderSummaries),
    "candidate workspace recentOrders must sort createdAt DESC, orderId ASC",
  );
  assert.ok(
    recentOrders.some(({ subscriptionId }) => subscriptionId === null),
    "candidate workspace recentOrders must demonstrate the null subscriptionId state",
  );
  assert.ok(
    recentOrders.some(({ fulfillmentStatus }) => fulfillmentStatus === null),
    "candidate workspace recentOrders must demonstrate the null fulfillmentStatus state",
  );

  const lookupFixture = readCandidateFixture("candidate-admin-order-lookup.json");
  assert.equal(lookupFixture.kind, "candidateOrderLookup", "candidate lookup fixture kind");
  assert.deepEqual(
    Object.keys(lookupFixture).sort(),
    ["kind", "request", "response"],
    "candidate lookup fixture fields",
  );
  assert.equal(
    UUID.test(lookupFixture.request?.orderId ?? ""),
    true,
    "candidate lookup fixture orderId must be a lowercase canonical UUID",
  );
  assert.ok(
    recentOrders.some(({ orderId }) => orderId === lookupFixture.request.orderId),
    "candidate lookup fixture orderId must belong to Example North recent orders",
  );
  assertMatches(
    candidate,
    { $ref: "#/components/schemas/Organization" },
    lookupFixture.response,
    "candidate lookup fixture response",
  );
  assert.deepEqual(
    lookupFixture.response,
    exampleNorth,
    "candidate lookup success must return the owning Example North organization",
  );
  assert.deepEqual(
    lookupFixture.response,
    exampleValues.get("OrderLookupOrganization"),
    "candidate lookup fixture must match the OrderLookupOrganization OpenAPI example",
  );

  const noMatchFixture = readCandidateFixture("candidate-admin-order-lookup-no-match.json");
  assert.equal(
    noMatchFixture.kind,
    "candidateOrderLookupNoMatch",
    "candidate no-match fixture kind",
  );
  assert.deepEqual(
    Object.keys(noMatchFixture).sort(),
    ["cases", "kind", "response"],
    "candidate no-match fixture fields",
  );
  const knownOrderOwners = new Map(
    recentOrders.map((order) => [order.orderId, exampleNorth.tenantId]),
  );
  assert.ok(
    Array.isArray(noMatchFixture.cases) && noMatchFixture.cases.length === 2,
    "candidate no-match fixture must declare both unknown and out-of-scope cases",
  );
  assert.deepEqual(
    noMatchFixture.cases.map(({ condition }) => condition).sort(),
    ["out_of_scope", "unknown"],
    "candidate no-match cases must name unknown and out_of_scope",
  );
  const unknownNoMatchCase = noMatchFixture.cases.find(({ condition }) => condition === "unknown");
  const outOfScopeNoMatchCase = noMatchFixture.cases.find(
    ({ condition }) => condition === "out_of_scope",
  );
  assert.ok(
    unknownNoMatchCase && outOfScopeNoMatchCase,
    "candidate no-match fixture must define both unknown and out_of_scope cases",
  );
  const knownOrganizationIds = new Set(organizations.map(({ tenantId }) => tenantId));
  function assertKnownNoMatchScope(caseValue, label) {
    assert.ok(
      Array.isArray(caseValue.authorizedTenantIds) && caseValue.authorizedTenantIds.length > 0,
      `${label} authorizedTenantIds must be a non-empty array`,
    );
    assert.equal(
      new Set(caseValue.authorizedTenantIds).size,
      caseValue.authorizedTenantIds.length,
      `${label} authorizedTenantIds must be unique`,
    );
    for (const tenantId of caseValue.authorizedTenantIds) {
      assert.equal(
        UUID.test(tenantId),
        true,
        `${label} authorized tenant ID must be a lowercase canonical UUID`,
      );
      assert.ok(
        knownOrganizationIds.has(tenantId),
        `${label} authorized tenant ID must be one of the searchable fixture organizations`,
      );
    }
  }
  assert.deepEqual(
    Object.keys(unknownNoMatchCase).sort(),
    ["authorizedTenantIds", "condition", "orderId"],
    "candidate unknown no-match case fields",
  );
  assert.equal(
    UUID.test(unknownNoMatchCase.orderId),
    true,
    "candidate unknown no-match case orderId must be a lowercase canonical UUID",
  );
  assert.equal(
    knownOrderOwners.has(unknownNoMatchCase.orderId),
    false,
    "candidate unknown no-match case orderId must not be a known fixture order",
  );
  assertKnownNoMatchScope(unknownNoMatchCase, "candidate unknown no-match case");
  assert.deepEqual(
    [...unknownNoMatchCase.authorizedTenantIds].sort(),
    [exampleNorth.tenantId, exampleSouth.tenantId].sort(),
    "candidate unknown no-match case must search the full known authorized scope",
  );
  assert.deepEqual(
    Object.keys(outOfScopeNoMatchCase).sort(),
    ["authorizedTenantIds", "condition", "orderId", "ownerTenantId"],
    "candidate out_of_scope no-match case fields",
  );
  assert.equal(
    outOfScopeNoMatchCase.orderId,
    lookupFixture.request.orderId,
    "candidate out_of_scope no-match case must use the known lookup order",
  );
  assert.equal(
    outOfScopeNoMatchCase.ownerTenantId,
    exampleNorth.tenantId,
    "candidate out_of_scope no-match order owner must be Example North",
  );
  assert.equal(
    knownOrderOwners.get(outOfScopeNoMatchCase.orderId),
    outOfScopeNoMatchCase.ownerTenantId,
    "candidate out_of_scope no-match case must reference an existing known order owner",
  );
  assertKnownNoMatchScope(outOfScopeNoMatchCase, "candidate out_of_scope no-match case");
  assert.equal(
    outOfScopeNoMatchCase.authorizedTenantIds.includes(outOfScopeNoMatchCase.ownerTenantId),
    false,
    "candidate out_of_scope no-match case scope must exclude the owning Example North tenant",
  );
  assert.deepEqual(
    outOfScopeNoMatchCase.authorizedTenantIds,
    [exampleSouth.tenantId],
    "candidate out_of_scope no-match case scope must contain only Example South",
  );
  assert.notEqual(
    unknownNoMatchCase.orderId,
    outOfScopeNoMatchCase.orderId,
    "candidate no-match cases must use distinct order UUIDs",
  );
  assertMatches(
    candidate,
    { $ref: "#/components/schemas/Problem" },
    noMatchFixture.response,
    "candidate lookup no-match response",
  );
  assert.equal(noMatchFixture.response.status, 404, "candidate lookup no-match status must be 404");
  assert.equal(
    noMatchFixture.response.code,
    "not_found",
    "candidate lookup no-match code must be not_found",
  );
  assertSanitizedCandidateProblem(noMatchFixture.response, "candidate lookup no-match response");
  assert.deepEqual(
    noMatchFixture.response,
    exampleValues.get("NotFoundProblem"),
    "candidate lookup no-match response must match the NotFoundProblem OpenAPI example",
  );
  const serializedNoMatchResponse = JSON.stringify(noMatchFixture.response);
  for (const identifier of [
    unknownNoMatchCase.orderId,
    outOfScopeNoMatchCase.orderId,
    outOfScopeNoMatchCase.ownerTenantId,
    ...outOfScopeNoMatchCase.authorizedTenantIds,
  ]) {
    assert.equal(
      serializedNoMatchResponse.includes(identifier),
      false,
      "candidate lookup no-match response must not reveal order or tenant identifiers",
    );
  }
  assert.doesNotMatch(
    serializedNoMatchResponse,
    /Example North|Example South|a1b2c3d4|b2c3d4e5|orderId|tenantId/u,
    "candidate lookup no-match response must not reveal order, tenant or organization data",
  );

  function validateQueueRequest(request, label) {
    assert.ok(
      request && typeof request === "object" && !Array.isArray(request),
      `${label} request must be an object`,
    );
    const allowed = ["status", "minAgeHours", "maxAgeHours", "limit", "cursor"];
    for (const key of Object.keys(request))
      assert.ok(
        allowed.includes(key),
        `${label} request has unsupported filter ${JSON.stringify(key)}`,
      );
    if (request.status !== undefined)
      assert.ok(
        ["awaiting_approval", "paid_not_ready", "activation_failed"].includes(request.status),
        `${label} request status must be a candidate queue status; found ${JSON.stringify(request.status)}`,
      );
    for (const field of ["minAgeHours", "maxAgeHours"]) {
      if (request[field] === undefined) continue;
      assert.equal(
        Number.isInteger(request[field]),
        true,
        `${label} request ${field} must be an integer`,
      );
      assert.ok(
        request[field] >= 0 && request[field] <= 8760,
        `${label} request ${field} must be within inclusive bounds 0-8760; found ${request[field]}`,
      );
    }
    if (request.minAgeHours !== undefined && request.maxAgeHours !== undefined) {
      assert.ok(
        request.minAgeHours <= request.maxAgeHours,
        `${label} request minAgeHours must not exceed maxAgeHours`,
      );
    }
    if (request.limit !== undefined) {
      assert.equal(
        Number.isInteger(request.limit),
        true,
        `${label} request limit must be an integer`,
      );
      assert.ok(
        request.limit >= 1 && request.limit <= 100,
        `${label} request limit must be within inclusive bounds 1-100; found ${request.limit}`,
      );
    }
    if (request.cursor !== undefined) {
      assert.equal(typeof request.cursor, "string", `${label} request cursor must be a string`);
      assert.ok(
        request.cursor.length >= 1 && request.cursor.length <= 512,
        `${label} request cursor must be 1-512 characters`,
      );
    }
    return {
      status: request.status,
      minAgeHours: request.minAgeHours,
      maxAgeHours: request.maxAgeHours,
      limit: request.limit ?? 25,
      cursor: request.cursor,
    };
  }

  function validateQueuePage(fixture, label) {
    assert.equal(fixture.kind, "candidateQueuePage", `${label} kind must be candidateQueuePage`);
    assert.deepEqual(
      Object.keys(fixture).sort(),
      ["kind", "page", "pageClock", "request"],
      `${label} fields`,
    );
    assert.equal(typeof fixture.pageClock, "string", `${label} pageClock must be a UTC date-time`);
    assert.ok(
      fixture.pageClock.endsWith("Z") && Number.isFinite(Date.parse(fixture.pageClock)),
      `${label} pageClock must be an RFC 3339 UTC timestamp ending in Z`,
    );
    assertMatches(
      candidate,
      { $ref: "#/components/schemas/QueuePage" },
      fixture.page,
      `${label} page`,
    );
    const request = validateQueueRequest(fixture.request, label);
    const items = fixture.page?.items;
    assert.ok(Array.isArray(items), `${label} items must be an array`);
    assert.ok(
      items.length <= request.limit,
      `${label} items must not exceed request limit ${request.limit}; found ${items.length}`,
    );
    if (fixture.page.nextCursor !== null) {
      assert.equal(
        items.length,
        request.limit,
        `${label} nonterminal page must contain exactly limit ${request.limit} items`,
      );
    }
    for (const [index, row] of items.entries()) {
      const rowLabel = `${label}.items[${index}]`;
      assertMatches(candidate, { $ref: "#/components/schemas/QueueRow" }, row, rowLabel);
      assert.ok(
        organizations.some(
          (organization) => JSON.stringify(organization) === JSON.stringify(row.organization),
        ),
        `${rowLabel} organization must be one of the searchable authorized organizations`,
      );
      const age = candidateWholeHoursSince(row.order.createdAt, fixture.pageClock);
      assert.ok(age >= 0, `${rowLabel} createdAt must not be after pageClock`);
      if (request.status !== undefined) {
        assert.equal(
          row.queueStatus,
          request.status,
          `${rowLabel} queueStatus ${JSON.stringify(row.queueStatus)} must match request status ${JSON.stringify(request.status)}`,
        );
      }
      if (request.minAgeHours !== undefined) {
        assert.ok(
          age >= request.minAgeHours,
          `${rowLabel} age ${age}h is below minAgeHours ${request.minAgeHours}`,
        );
      }
      if (request.maxAgeHours !== undefined) {
        assert.ok(
          age <= request.maxAgeHours,
          `${rowLabel} age ${age}h is above maxAgeHours ${request.maxAgeHours}`,
        );
      }
      if (row.order.status === "pendingApproval") {
        assert.equal(
          row.queueStatus,
          "awaiting_approval",
          `${rowLabel} pendingApproval must map to awaiting_approval; found ${JSON.stringify(row.queueStatus)}`,
        );
        assert.notEqual(
          row.order.fulfillmentStatus,
          "failed",
          `${rowLabel} awaiting approval cannot carry terminal failure`,
        );
      } else if (row.order.status === "pendingReadiness") {
        assert.equal(
          row.queueStatus,
          "paid_not_ready",
          `${rowLabel} pendingReadiness must map to paid_not_ready; found ${JSON.stringify(row.queueStatus)}`,
        );
        assert.notEqual(
          row.order.fulfillmentStatus,
          "failed",
          `${rowLabel} retryable readiness must never appear as terminal failure`,
        );
        assert.ok(
          ["awaitingEvidence", "verifying", "ready"].includes(row.order.fulfillmentStatus),
          `${rowLabel} paid_not_ready must keep a nonterminal fulfillment status`,
        );
      } else if (row.order.status === "failed") {
        assert.equal(
          row.queueStatus,
          "activation_failed",
          `${rowLabel} failed order must map to activation_failed; found ${JSON.stringify(row.queueStatus)}`,
        );
        assert.equal(
          row.order.fulfillmentStatus,
          "failed",
          `${rowLabel} activation_failed must have terminal fulfillment status failed; found ${JSON.stringify(row.order.fulfillmentStatus)}`,
        );
      } else {
        assert.fail(
          `${rowLabel} order status ${JSON.stringify(row.order.status)} is not queue-eligible; only pendingApproval, pendingReadiness and failed are allowed`,
        );
      }
    }
    for (let index = 1; index < items.length; index++) {
      assert.ok(
        candidateCompareOrderSummaries(items[index - 1].order, items[index].order) < 0,
        `${label} items must sort createdAt DESC, orderId ASC`,
      );
    }
    return { fixture, request, items };
  }

  const queueFirst = validateQueuePage(
    readCandidateFixture("candidate-admin-work-queue-first.json"),
    "candidate queue first page",
  );
  const queueNext = validateQueuePage(
    readCandidateFixture("candidate-admin-work-queue-next.json"),
    "candidate queue next page",
  );
  const queueOutcomes = validateQueuePage(
    readCandidateFixture("candidate-admin-work-queue-outcomes.json"),
    "candidate queue outcomes",
  );
  assert.deepEqual(
    queueFirst.fixture.page,
    exampleValues.get("AdminWorkQueueFirstPage"),
    "candidate queue first fixture must match the AdminWorkQueueFirstPage OpenAPI example",
  );
  assert.deepEqual(
    queueNext.fixture.page,
    exampleValues.get("AdminWorkQueueNextPage"),
    "candidate queue next fixture must match the AdminWorkQueueNextPage OpenAPI example",
  );
  assert.deepEqual(
    queueOutcomes.fixture.page,
    exampleValues.get("AdminWorkQueueOutcomes"),
    "candidate queue outcomes fixture must match the AdminWorkQueueOutcomes OpenAPI example",
  );

  const outcomeStatuses = queueOutcomes.items.map(({ queueStatus }) => queueStatus);
  for (const queueStatus of ["awaiting_approval", "paid_not_ready", "activation_failed"]) {
    assert.ok(
      outcomeStatuses.includes(queueStatus),
      `candidate queue outcomes must include ${queueStatus}`,
    );
  }
  assert.ok(
    queueOutcomes.items.some(
      ({ queueStatus, order }) =>
        queueStatus === "paid_not_ready" && order.fulfillmentStatus === "verifying",
    ),
    "candidate queue outcomes must show retryable paid_not_ready with verifying fulfillment",
  );
  assert.ok(
    queueOutcomes.items.some(
      ({ queueStatus, order }) =>
        queueStatus === "activation_failed" && order.fulfillmentStatus === "failed",
    ),
    "candidate queue outcomes must show terminal activation_failed with failed fulfillment",
  );
  assert.equal(
    queueOutcomes.fixture.page.nextCursor,
    null,
    "candidate queue outcomes final page nextCursor must be null",
  );

  assert.equal(
    queueFirst.fixture.request.status,
    "paid_not_ready",
    "candidate queue first page request status must be paid_not_ready",
  );
  assert.equal(
    queueFirst.fixture.request.minAgeHours,
    24,
    "candidate queue first page request minAgeHours must be 24",
  );
  assert.equal(
    queueFirst.fixture.request.maxAgeHours,
    undefined,
    "candidate queue first page request must omit maxAgeHours to prove omitted bounds do not limit age",
  );
  assert.equal(
    queueFirst.fixture.request.limit,
    1,
    "candidate queue first page request limit must be 1",
  );
  assert.equal(
    queueFirst.fixture.request.cursor,
    undefined,
    "candidate queue first page request must not carry a cursor",
  );
  assert.equal(
    typeof queueFirst.fixture.page.nextCursor,
    "string",
    "candidate queue first page must return a cursor because another match exists",
  );
  assert.equal(
    queueNext.fixture.pageClock,
    queueFirst.fixture.pageClock,
    "candidate queue continuation must keep the first-page clock",
  );
  assert.equal(
    queueNext.fixture.request.cursor,
    queueFirst.fixture.page.nextCursor,
    "candidate queue continuation cursor must equal first-page nextCursor",
  );
  for (const key of ["status", "minAgeHours", "maxAgeHours", "limit"]) {
    assert.deepEqual(
      queueNext.fixture.request[key],
      queueFirst.fixture.request[key],
      `candidate queue continuation must keep request ${key}`,
    );
  }
  assert.equal(
    queueNext.fixture.page.nextCursor,
    null,
    "candidate queue final page nextCursor must be null",
  );
  const eligible = queueOutcomes.items
    .filter((row) => {
      if (queueFirst.request.status !== undefined && row.queueStatus !== queueFirst.request.status)
        return false;
      const age = candidateWholeHoursSince(row.order.createdAt, queueFirst.fixture.pageClock);
      if (queueFirst.request.minAgeHours !== undefined && age < queueFirst.request.minAgeHours)
        return false;
      if (queueFirst.request.maxAgeHours !== undefined && age > queueFirst.request.maxAgeHours)
        return false;
      return true;
    })
    .sort((left, right) => candidateCompareOrderSummaries(left.order, right.order));
  assert.ok(
    eligible.length > queueFirst.request.limit,
    "candidate queue continuation proof requires more eligible rows than the page limit",
  );
  const firstPage = eligible.slice(0, queueFirst.request.limit);
  const nextPage = eligible.slice(queueFirst.request.limit, queueFirst.request.limit * 2);
  assert.deepEqual(
    queueFirst.items,
    firstPage,
    "candidate queue first page must equal the first eligible slice in deterministic order",
  );
  assert.deepEqual(
    queueNext.items,
    nextPage,
    "candidate queue next page must continue with the next eligible slice without repeat or omission",
  );
  assert.deepEqual(
    [...queueFirst.items, ...queueNext.items],
    eligible,
    "candidate queue pages must cover every eligible row exactly once in deterministic order",
  );

  const problemsFixture = readCandidateFixture("candidate-admin-problems.json");
  assert.equal(
    problemsFixture.kind,
    "candidateProblemCatalog",
    "candidate problems fixture kind must be candidateProblemCatalog",
  );
  assert.deepEqual(
    Object.keys(problemsFixture).sort(),
    ["examples", "kind"],
    "candidate problems fixture fields",
  );
  assert.ok(
    Array.isArray(problemsFixture.examples),
    "candidate problems fixture examples must be an array",
  );
  assert.equal(
    problemsFixture.examples.length,
    CANDIDATE_ADMIN_WORKSPACE_PROBLEMS.length,
    "candidate problems fixture must contain exactly the five reachable failure classes",
  );
  const catalogByCode = new Map();
  for (const problem of problemsFixture.examples) {
    assertMatches(
      candidate,
      { $ref: "#/components/schemas/Problem" },
      problem,
      "candidate problem catalog example",
    );
    assert.equal(
      PROBLEM_CODES.get(problem.code),
      problem.status,
      `candidate problem catalog ${problem.code} status must match its frozen status mapping`,
    );
    assertSanitizedCandidateProblem(problem, `candidate problem catalog ${problem.code}`);
    catalogByCode.set(problem.code, problem);
  }
  for (const [exampleName, status, code] of CANDIDATE_ADMIN_WORKSPACE_PROBLEMS) {
    const problem = catalogByCode.get(code);
    assert.ok(problem, `candidate problem catalog must contain ${code}`);
    assert.equal(
      problem.status,
      status,
      `candidate problem catalog ${code} status must be ${status}`,
    );
    assert.deepEqual(
      exampleValues.get(exampleName),
      problem,
      `candidate OpenAPI example ${exampleName} must match the problem catalog ${code} response`,
    );
  }
  assert.deepEqual(
    noMatchFixture.response,
    catalogByCode.get("not_found"),
    "candidate lookup no-match response must equal the catalog not_found response",
  );

  for (const expected of CANDIDATE_ADMIN_WORKSPACE_OPERATIONS) {
    const operation = candidate.paths?.[expected.path]?.[expected.method];
    for (const [slot, exampleName] of Object.entries(expected.successExamples)) {
      assertCommerceSuccessBody(
        candidate,
        operation,
        200,
        "application/json",
        exampleValues.get(exampleName),
        `candidate ${expected.operationId} 200 example ${slot} (${exampleName})`,
      );
    }
  }

  return {
    operations: candidateOperations.length,
    schemas: Object.keys(schemas).length,
    examples: Object.keys(candidateExamples).length,
    fixtures: candidateFixtureFiles.length,
    errors: problemsFixture.examples.length,
  };
}

function main() {
  if (process.argv.length > 2) {
    process.stderr.write(
      "Usage: node tools/verify-commerce-contract.mjs (no arguments accepted)\n",
    );
    process.exitCode = 1;
    return;
  }
  const root =
    process.env.TECK_COMMERCE_CONTRACT_ROOT ??
    path.resolve(path.dirname(fileURLToPath(import.meta.url)), "../contracts/commerce");
  const internalRoot = process.env.TECK_COMMERCE_INTERNAL_V2_ROOT ?? path.resolve(root, "grpc/v2");
  const summary = verifyCommerceContract({ root, internalRoot });
  console.log(
    `Validated ${summary.operations} operations, ${summary.edgeRoutes} edge routes, ${summary.serviceDocuments} service documents, ${summary.transportProfiles} transport profiles, ${summary.fixtures} fixtures, ${summary.eventSchemas} event schemas, ${summary.protobufMessages} protobuf messages and the license verification matrix.`,
  );
}

if (import.meta.main) main();
