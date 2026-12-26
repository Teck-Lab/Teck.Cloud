import { readdirSync, readFileSync } from "node:fs";
import { isDeepStrictEqual } from "node:util";
import { parse } from "yaml";

const directory = new URL("./", import.meta.url);
const fixtureId =
  "https://api.teck.cloud/contracts/worker-capacity/v1/compute/decision.schema.json";
const scopes = ["workspace", "tenant"];
const deletionProofs = new Map([
  ["oracle-arm", "instance_and_volumes_deleted"],
  ["docker-sandboxes", "sandbox_removed"],
  ["github-codespaces", "codespace_deleted"],
]);
const candidates = ["cloudflare-sandboxes", "upstash-box"];
const providerIds = [...deletionProofs.keys(), ...candidates];
const providerRules = {
  "oracle-arm": { modes: ["always_free"], controls: ["private-network", "bounded-ttl"] },
  "docker-sandboxes": {
    modes: ["included", "metered"],
    controls: ["bounded-ttl", "no-public-ports"],
  },
  "github-codespaces": { modes: ["personal"], controls: ["no-public-ports", "bounded-ttl"] },
};
const dimensions = ["compute", "storage", "egress"];
const overrun = "settlement_exceeds_reservation";
const paidSpend = "paid_spend_incurred";
const problemStatuses = {
  VALIDATION_FAILED: 400,
  UNAUTHENTICATED: 401,
  FORBIDDEN: 403,
  NOT_FOUND: 404,
  INTENT_CONFLICT: 409,
  STALE_REVISION: 409,
  QUOTE_MISMATCH: 409,
  SERVICE_UNAVAILABLE: 503,
};

function requireThat(condition, message) {
  if (!condition) throw new Error(message);
}

function compare(actual, expected, label) {
  if (isDeepStrictEqual(actual, expected)) return;
  if (
    (isObject(actual) && isObject(expected)) ||
    (Array.isArray(actual) && Array.isArray(expected) && actual.length === expected.length)
  ) {
    for (const key of new Set([...Object.keys(actual), ...Object.keys(expected)])) {
      compare(actual[key], expected[key], `${label}.${key}`);
    }
  }
  throw new Error(`${label}: expected ${JSON.stringify(expected)}, got ${JSON.stringify(actual)}`);
}

function isObject(value) {
  return value !== null && typeof value === "object" && !Array.isArray(value);
}

function read(name) {
  return readFileSync(new URL(name, directory), "utf8");
}

function parseFile(name, parseText) {
  try {
    return parseText(read(name));
  } catch (error) {
    throw new Error(`${name}: ${error.message}`);
  }
}

function resolveRef(document, ref) {
  if (ref === "#") return document;
  requireThat(ref.startsWith("#/"), `unsupported schema reference ${ref}`);
  let value = document;
  for (const segment of decodeURIComponent(ref.slice(2)).split("/")) {
    const key = segment.replaceAll("~1", "/").replaceAll("~0", "~");
    requireThat(value != null && Object.hasOwn(value, key), `unresolved reference ${ref}`);
    value = value[key];
  }
  return value;
}

const utcDateTime = /^(\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2})(\.\d+)?Z$/;

function validFormat(value, format) {
  switch (format) {
    case "date-time": {
      const match = utcDateTime.exec(value);
      const time = Date.parse(value);
      return match && Number.isFinite(time) && new Date(time).toISOString().startsWith(match[1]);
    }
    case "uuid":
      return /^[\da-f]{8}-(?:[\da-f]{4}-){3}[\da-f]{12}$/i.test(value);
    case "uri":
    case "uri-reference":
      return (
        !/[^\x21-\x7e]|[<>"{}|\\^`]|%(?![\da-f]{2})/i.test(value) &&
        (format === "uri-reference" || /^[a-z][a-z\d+.-]*:/i.test(value)) &&
        URL.canParse(value, "https://api.teck.cloud/")
      );
    default:
      throw new Error(`unsupported schema format ${format}`);
  }
}

const typeChecks = {
  object: isObject,
  array: Array.isArray,
  string: (value) => typeof value === "string",
  boolean: (value) => typeof value === "boolean",
  integer: Number.isInteger,
  number: (value) => typeof value === "number" && Number.isFinite(value),
  null: (value) => value === null,
};

// Validate the schema subset used here, keeping the failing instance path. Each descent
// into a property or item starts a new ref chain, so recursive schemas can follow finite data.
function schemaIssue(document, schema, value, path, refs = []) {
  const check = (child) => schemaIssue(document, child, value, path, refs);
  const issue = (message) => `${path}: ${message}`;
  if (typeof schema === "boolean") return schema ? null : issue("schema forbids this value");
  requireThat(isObject(schema), `${path}: expected a schema object`);
  if (schema.$ref) {
    requireThat(!refs.includes(schema.$ref), `${path}: cyclic reference ${schema.$ref}`);
    const target = resolveRef(document, schema.$ref);
    const error = schemaIssue(document, target, value, path, [...refs, schema.$ref]);
    if (error) return error;
  }
  if (schema.type) {
    const types = [schema.type].flat();
    if (!types.some((type) => typeChecks[type](value)))
      return issue(`expected ${types.join(" or ")}`);
  }
  if (Object.hasOwn(schema, "const") && !isDeepStrictEqual(value, schema.const)) {
    return issue(`expected ${JSON.stringify(schema.const)}`);
  }
  if (schema.enum && !schema.enum.some((item) => isDeepStrictEqual(value, item))) {
    return issue(`not in ${JSON.stringify(schema.enum)}: ${JSON.stringify(value)}`);
  }
  if (isObject(value)) {
    for (const key of schema.required ?? []) {
      if (!Object.hasOwn(value, key)) return issue(`missing property ${key}`);
    }
    for (const [key, item] of Object.entries(value)) {
      const properties = schema.properties ?? {};
      if (Object.hasOwn(properties, key)) {
        const error = schemaIssue(document, properties[key], item, `${path}.${key}`);
        if (error) return error;
      } else if (schema.additionalProperties !== undefined) {
        const error = schemaIssue(document, schema.additionalProperties, item, `${path}.${key}`);
        if (error) return error;
      }
    }
  }
  if (Array.isArray(value)) {
    if (value.length < schema.minItems) return issue(`expected at least ${schema.minItems} items`);
    if (value.length > schema.maxItems) return issue(`expected at most ${schema.maxItems} items`);
    for (const [index, item] of value.entries()) {
      if (
        schema.uniqueItems &&
        value.slice(0, index).some((other) => isDeepStrictEqual(item, other))
      ) {
        return issue(`duplicate array item at index ${index}`);
      }
      if (schema.items !== undefined) {
        const error = schemaIssue(document, schema.items, item, `${path}[${index}]`);
        if (error) return error;
      }
    }
  }
  if (typeof value === "string") {
    if (schema.minLength !== undefined && [...value].length < schema.minLength) {
      return issue(`expected at least ${schema.minLength} characters`);
    }
    if (schema.pattern && !new RegExp(schema.pattern, "u").test(value)) {
      return issue(`does not match ${schema.pattern}`);
    }
    if (schema.format && !validFormat(value, schema.format)) {
      return issue(`invalid ${schema.format}: ${JSON.stringify(value)}`);
    }
  }
  if (typeof value === "number") {
    if (value < schema.minimum) return issue(`must be at least ${schema.minimum}`);
    if (value > schema.maximum) return issue(`must be at most ${schema.maximum}`);
  }
  for (const child of schema.allOf ?? []) {
    const error = check(child);
    if (error) return error;
  }
  if (schema.if !== undefined) {
    const child = check(schema.if) ? schema.else : schema.then;
    if (child !== undefined) {
      const error = check(child);
      if (error) return error;
    }
  }
  if (schema.oneOf) {
    const errors = schema.oneOf.map(check);
    const matches = errors.filter((error) => !error).length;
    if (matches === 0) return issue(`no oneOf branch matched (${errors.join("; ")})`);
    if (matches !== 1) return issue(`${matches} oneOf branches matched; expected one`);
  }
  return null;
}

function validate(document, schema, value, label) {
  const error = schemaIssue(document, schema, value, label);
  requireThat(!error, error);
}

function deepMerge(base, overrides) {
  const merged = { ...base };
  for (const [key, value] of Object.entries(overrides)) {
    const previous = base[key];
    merged[key] = isObject(previous) && isObject(value) ? deepMerge(previous, value) : value;
  }
  return merged;
}

function indexed(items, label) {
  const entries = new Map();
  for (const item of items) {
    requireThat(!entries.has(item.id), `${label}: duplicate ID ${item.id}`);
    entries.set(item.id, item);
  }
  return entries;
}

function inputResolver(schema, cases) {
  const byId = indexed(cases, "decision cases");
  const resolved = new Map();
  const resolving = new Set();
  function resolve(input, label) {
    if (Object.hasOwn(input, "base")) {
      const id = input.base;
      requireThat(byId.has(id), `${label}: unknown input base ${id}`);
      requireThat(!resolving.has(id), `${label}: cyclic input base ${id}`);
      if (!resolved.has(id)) {
        resolving.add(id);
        resolved.set(id, resolve(byId.get(id).input, `decision ${id}`));
        resolving.delete(id);
      }
      input = deepMerge(resolved.get(id), input.overrides);
    }
    validate(schema, schema.$defs.decisionInput, input, `${label} resolved input`);
    return input;
  }
  return resolve;
}

function reached(at, deadline) {
  const difference = Date.parse(at) - Date.parse(deadline);
  // RFC 3339 permits fractions beyond the precision of JavaScript Date.
  const fraction = (time) => utcFraction(time).slice(1);
  return difference !== 0 ? difference > 0 : fraction(at) >= fraction(deadline);
}

function utcFraction(at) {
  const digits = utcDateTime.exec(at)[2]?.slice(1).replace(/0+$/, "");
  return digits ? `.${digits}` : "";
}

function plusMinutes(at, minutes) {
  const fraction = utcFraction(at);
  return new Date(Date.parse(at) + minutes * 60_000)
    .toISOString()
    .replace(/\.\d{3}Z$/, `${fraction}Z`);
}

function quotaQuantity(quota, kind) {
  return BigInt(quota.remainingByKind[kind] ?? "0");
}

function price(provider, label) {
  const { rateStatus, includedQuota, costLines } = provider;
  if (rateStatus !== "verified") return null;
  let gross = 0n;
  let included = 0n;
  const quotaHold = {};
  const canCredit =
    includedQuota.reliedOn && includedQuota.status === "known" && includedQuota.coversConfiguration;
  const ratesByKind = new Map();
  for (const { kind, unit, quantity, rateMicrosPerUnit, costUnits } of costLines) {
    // One normalized native unit and conservative rate per dimension.
    const basis = [unit, rateMicrosPerUnit];
    if (ratesByKind.has(kind)) compare(basis, ratesByKind.get(kind), `${label} ${kind} basis`);
    else ratesByKind.set(kind, basis);
    const units = BigInt(quantity);
    const rate = BigInt(rateMicrosPerUnit);
    const cost = units * rate;
    compare(cost.toString(), costUnits, `${label} ${kind} cost line`);
    gross += cost;
    if (!canCredit || rate === 0n) continue;
    const held = quotaHold[kind] ?? 0n;
    const remaining = quotaQuantity(includedQuota, kind) - held;
    let covered = units;
    if (remaining < units) covered = remaining;
    quotaHold[kind] = held + covered;
    included += covered * rate;
  }
  return { gross, included, billable: gross - included, quotaHold };
}

function storagePricedThrough(lines, boundMinutes) {
  const storage = lines.filter(({ kind }) => kind === "storage");
  return (
    storage.length > 0 &&
    storage.every(({ storageBasis, quantity }) => {
      if (!storageBasis || storageBasis.pricedThroughMinutes < boundMinutes) return false;
      const { pricedThroughMinutes, maxUnits, billingWindowMinutes } = storageBasis;
      return (
        BigInt(quantity) * BigInt(billingWindowMinutes) >=
        BigInt(maxUnits) * BigInt(pricedThroughMinutes)
      );
    })
  );
}

function evaluate(input, label, checkOrder, pricing = price(input.provider, label), taskExposure) {
  // Callers supply explicit cumulative exposure. A null component is known-incomplete
  // history and must deny admission for that per-task rule, never default to zero.
  requireThat(
    isObject(taskExposure) &&
      (taskExposure.durationMinutes === null ||
        (Number.isInteger(taskExposure.durationMinutes) && taskExposure.durationMinutes >= 0)) &&
      (taskExposure.costUnits === null ||
        (typeof taskExposure.costUnits === "bigint" && taskExposure.costUnits >= 0n)),
    `${label}: cumulative task exposure must be demonstrated or explicitly unavailable`,
  );
  const { durationMinutes: priorDurationMinutes, costUnits: priorCostUnits } = taskExposure;
  const { request, policy, provider, usage, evaluatedAt, existingQuoteExpiresAt } = input;
  const { includedQuota, rateStatus, optIns, runtimeDeadlineMinutes, cleanupDeadlineMinutes } =
    provider;
  const { durationMinutes, providerId } = request;
  const rules = Object.hasOwn(providerRules, providerId) ? providerRules[providerId] : null;
  compare(policy.paidAllowanceCostUnits, "0", `${label} kickoff paid allowance`);
  const { gross, included, billable } = pricing ?? { gross: null, billable: null };
  const concurrencyExceeded = (scope) =>
    usage[scope].activeLeases >= policy[scope].maxConcurrentLeases;
  const periodExceeded = (scope) => {
    const { periodReservedCostUnits, periodSettledCostUnits } = usage[scope];
    return (
      gross !== null &&
      BigInt(periodReservedCostUnits) + BigInt(periodSettledCostUnits) + gross >
        BigInt(policy[scope].periodCapCostUnits)
    );
  };
  const failures = {
    provider_not_qualified: !rules,
    provider_mode_invalid: rules && !rules.modes.includes(provider.mode),
    provider_not_allowlisted: !policy.allowedProviders.includes(providerId),
    repository_not_allowlisted: !policy.allowedRepositories.some((repo) =>
      isDeepStrictEqual(repo, request.repository),
    ),
    branch_not_allowed:
      !policy.allowedBranches.includes(request.branch) &&
      !policy.allowedBranchPrefixes.some((prefix) => request.branch.startsWith(prefix)),
    region_not_allowlisted:
      !provider.regionEligible || !policy.allowedRegions.includes(request.region),
    shape_not_allowlisted: !provider.shapeEligible || !policy.allowedShapes.includes(request.shape),
    capability_unsupported: [...(rules?.controls ?? []), ...request.requiredCapabilities].some(
      (cap) => !provider.capabilities.includes(cap),
    ),
    opt_in_required:
      providerId === "github-codespaces" && !(optIns.repositoryOwner && optIns.personalAccount),
    provider_max_duration_exceeded:
      durationMinutes > provider.maxDurationMinutes ||
      (runtimeDeadlineMinutes !== null && durationMinutes > runtimeDeadlineMinutes),
    execution_deadline_unbounded:
      runtimeDeadlineMinutes === null ||
      cleanupDeadlineMinutes === null ||
      runtimeDeadlineMinutes > provider.maxDurationMinutes ||
      provider.deletionControl !== "verified" ||
      (rateStatus === "verified" &&
        !storagePricedThrough(provider.costLines, durationMinutes + cleanupDeadlineMinutes)),
    volume_cleanup_unverified:
      provider.ownedPersistentVolumes > 0 && provider.volumeDisposalControl !== "verified",
    per_task_duration_exceeded:
      priorDurationMinutes === null ||
      priorDurationMinutes + durationMinutes > policy.perTask.maxDurationMinutes,
    per_task_budget_exceeded:
      priorCostUnits === null ||
      (gross !== null && priorCostUnits + gross > BigInt(policy.perTask.maxCostUnits)),
    workspace_concurrency_exceeded: concurrencyExceeded("workspace"),
    tenant_concurrency_exceeded: concurrencyExceeded("tenant"),
    workspace_period_cap_exceeded: periodExceeded("workspace"),
    tenant_period_cap_exceeded: periodExceeded("tenant"),
    rate_missing: rateStatus === "missing",
    rate_unverified: rateStatus === "unverified",
    included_quota_unknown: includedQuota.reliedOn && includedQuota.status === "unknown",
    included_quota_uncertain:
      includedQuota.reliedOn &&
      (includedQuota.status === "uncertain" ||
        (includedQuota.status === "known" && !includedQuota.coversConfiguration)),
    no_overage_control_required: includedQuota.reliedOn && provider.noOverageControl !== "verified",
    scope_suspended: scopes.some(
      (scope) => usage[scope].suspended || BigInt(usage[scope].periodBillableCostUnits) > 0n,
    ),
    budgets_disabled: !policy.budgetsEnabled,
    paid_allowance_exceeded: billable !== null && billable > BigInt(policy.paidAllowanceCostUnits),
    quote_expired: existingQuoteExpiresAt && reached(evaluatedAt, existingQuoteExpiresAt),
  };
  if (checkOrder) checkOrder(Object.keys(failures));
  const reasonCodes = Object.keys(failures).filter((code) => failures[code]);
  if (reasonCodes.length) return { allowed: false, reasonCodes, reservation: null };
  const expiresAt = plusMinutes(evaluatedAt, durationMinutes);
  return {
    allowed: true,
    reasonCodes,
    reservation: {
      grossCostUnits: gross.toString(),
      includedCostUnits: included.toString(),
      billableCostUnits: billable.toString(),
      durationMinutes,
      quoteExpiresAt: plusMinutes(evaluatedAt, policy.quoteValidityMinutes),
      expiresAt,
      cleanupDeadlineAt: plusMinutes(expiresAt, cleanupDeadlineMinutes),
    },
  };
}

const pendingCleanup = {
  cleanup: "pending",
  settlement: "pending",
  settledCostUnits: null,
  settledBillableCostUnits: null,
};

function matchesOperation({ pins, snapshot }, { billingBinding, operationId }) {
  return isDeepStrictEqual(pins, billingBinding) && snapshot.operationId === operationId;
}

function matchesResource({ snapshot }, { vendorId }) {
  return snapshot.vendorId === null || snapshot.vendorId === vendorId;
}

function matchesObservation(record, observation) {
  return matchesOperation(record, observation) && matchesResource(record, observation);
}

function applyEvidence(current, providerId, ownedVolumeCount, observation, label) {
  if (observation.freshness !== "authoritative") return current;
  let { cleanup } = current;
  // While allocated, accept final billing independently; release must start cleanup.
  if (current.state !== "allocated") {
    const proof = observation.cleanup;
    if (proof === deletionProofs.get(providerId)) {
      cleanup =
        providerId === "docker-sandboxes" &&
        ownedVolumeCount > 0 &&
        !observation.ownedVolumesDisposed
          ? "unconfirmed"
          : "confirmed";
    } else if (proof === "pending") cleanup = "pending";
    else if (
      proof === "stopped" ||
      proof === "failed" ||
      (providerId === "oracle-arm" && proof === "instance_deleted")
    )
      cleanup = "unconfirmed";
    else return current; // Evidence for a different provider cannot establish closure.
  }
  const finalCost = (key) => {
    if (current[key] !== null && observation[key] !== null)
      compare(observation[key], current[key], `${label} immutable final ${key}`);
    return current[key] ?? observation[key];
  };
  const settledCostUnits = finalCost("settledCostUnits");
  const settledBillableCostUnits = finalCost("settledBillableCostUnits");
  return {
    cleanup: current.cleanup === "confirmed" ? "confirmed" : cleanup,
    settlement:
      settledCostUnits !== null && settledBillableCostUnits !== null ? "confirmed" : "pending",
    settledCostUnits,
    settledBillableCostUnits,
  };
}

function settlementViolation(evidence, gross) {
  const { settledCostUnits, settledBillableCostUnits } = evidence;
  if (settledCostUnits !== null && BigInt(settledCostUnits) > gross) return overrun;
  if (settledBillableCostUnits !== null && BigInt(settledBillableCostUnits) > 0n) return paidSpend;
  return null;
}

function settlementOutcome(evidence, reasonCode) {
  if (reasonCode) return "quarantined";
  return evidence.settlement === "confirmed" && evidence.cleanup === "confirmed"
    ? "released"
    : "release_pending";
}

function verifyMatrix(rows) {
  for (const { id, input, expected } of indexed(rows, "cleanup matrix").values()) {
    const { providerId, mode, reservedCostUnits, ownedVolumeCount, observation } = input;
    const label = `cleanup row ${id}`;
    const { billingBinding, operationId, vendorId } = observation;
    compare(billingBinding.mode, mode, `${label} billing mode`);
    if (!deletionProofs.has(providerId) || mode === "candidate") {
      compare(
        {
          state: "denied",
          reservation: null,
          cleanup: null,
          settlement: null,
          settledCostUnits: null,
          settledBillableCostUnits: null,
          scopeSuspended: false,
          entitlementFreed: false,
          reasonCode: "provider_not_qualified",
          ledgerReleases: 0,
        },
        expected,
        label,
      );
      continue;
    }
    const snapshot = { ...pendingCleanup, state: "release_pending", operationId, vendorId };
    const matched = matchesObservation({ snapshot, pins: billingBinding }, observation);
    const applied = matched
      ? applyEvidence(snapshot, providerId, ownedVolumeCount, observation, label)
      : snapshot;
    const { cleanup, settlement, settledCostUnits, settledBillableCostUnits } = applied;
    const evidence = { cleanup, settlement, settledCostUnits, settledBillableCostUnits };
    const reasonCode = settlementViolation(evidence, BigInt(reservedCostUnits));
    const state = settlementOutcome(evidence, reasonCode);
    compare(
      {
        state,
        reservation: state === "released" ? "released" : "held",
        ...evidence,
        entitlementFreed:
          matched &&
          providerId === "docker-sandboxes" &&
          mode === "included" &&
          observation.freshness === "authoritative" &&
          observation.cleanup === "sandbox_removed",
        reasonCode,
        scopeSuspended: reasonCode !== null,
        ledgerReleases: Number(state === "released"),
      },
      expected,
      label,
    );
  }
}

function amend(snapshot, changes) {
  if (Object.entries(changes).some(([key, value]) => value !== snapshot[key])) {
    Object.assign(snapshot, changes);
    snapshot.revision = (BigInt(snapshot.revision) + 1n).toString();
  }
}

function providerPins({ accountId, mode, entitlementId }) {
  return { accountId, mode, entitlementId };
}

function billingKey({ accountId, mode, entitlementId }) {
  return JSON.stringify([accountId, mode, entitlementId]);
}

function lifecycle(input, foreignQuotes = []) {
  // Each target is a separate intent on the same authorized scoped lease.
  const providerFacts = structuredClone(input.provider);
  let store = {
    quotes: new Map(),
    latestQuote: new Map(),
    allocations: new Map(),
    // Present in the fixture as other-scope records; allocation never looks here.
    foreignQuotes: new Map(foreignQuotes.map((quote) => [quote.id, quote])),
    usage: structuredClone(input.usage),
    provider: providerFacts,
    quotaByBinding: new Map([[billingKey(providerFacts), providerFacts.includedQuota]]),
    unavailableTaskAccounting: new Set(),
  };
  let clock = input.evaluatedAt;
  const counters = { vendorAllocateCalls: 0, vendorCleanupCalls: 0, ledgerReleases: 0 };

  // Each target models a separate intent on this one scoped lease. Prior released
  // allocations retain final settled gross and, when dispatched and adopted, admitted
  // duration for cumulative task-limit accounting. Null marks known-incomplete history.
  function releasedTaskExposure(label) {
    let durationMinutes = store.unavailableTaskAccounting.has("duration") ? null : 0;
    let costUnits = store.unavailableTaskAccounting.has("cost") ? null : 0n;
    for (const {
      snapshot: prior,
      dispatched,
      durationMinutes: admittedDuration,
    } of store.allocations.values()) {
      if (prior.reservation !== "released") continue;
      if (costUnits !== null) {
        compare(typeof prior.settledCostUnits, "string", `${label}: released task settled gross`);
        costUnits += BigInt(prior.settledCostUnits);
      }
      if (durationMinutes !== null && dispatched && prior.vendorId !== null) {
        compare(typeof admittedDuration, "number", `${label}: released task admitted duration`);
        durationMinutes += admittedDuration;
      }
    }
    return { durationMinutes, costUnits };
  }

  function post(activeDelta, reservedDelta, settledDelta) {
    for (const scope of scopes) {
      const usageScope = store.usage[scope];
      usageScope.activeLeases += activeDelta;
      usageScope.periodReservedCostUnits = (
        BigInt(usageScope.periodReservedCostUnits) + reservedDelta
      ).toString();
      usageScope.periodSettledCostUnits = (
        BigInt(usageScope.periodSettledCostUnits) + settledDelta
      ).toString();
    }
  }

  function suspend(billable = 0n) {
    for (const scope of scopes) {
      const usageScope = store.usage[scope];
      usageScope.suspended = true;
      usageScope.periodBillableCostUnits = (
        BigInt(usageScope.periodBillableCostUnits) + billable
      ).toString();
    }
  }

  function adjustQuota(quota, kind, delta, label) {
    const remaining = quotaQuantity(quota, kind) + delta;
    requireThat(remaining >= 0n, `${label}: ${kind} quota underflow`);
    quota.remainingByKind[kind] = remaining.toString();
  }

  function close(
    record,
    label,
    {
      unused = false,
      releaseRequested = record.snapshot.releaseRequested,
      evidence = record.snapshot,
    } = {},
  ) {
    const { snapshot, gross } = record;
    requireThat(
      !record.posted && snapshot.reservation === "held",
      `${label}: duplicate ledger release`,
    );
    requireThat(
      unused
        ? snapshot.vendorId === null &&
            ["reserved", "allocating", "unknown"].includes(snapshot.state)
        : settlementOutcome(evidence, settlementViolation(evidence, gross)) === "released",
      `${label}: released before authoritative proof`,
    );
    const settled = unused ? 0n : BigInt(evidence.settledCostUnits);
    amend(snapshot, {
      cleanup: unused ? "not_required" : evidence.cleanup,
      settlement: "confirmed",
      settledCostUnits: settled.toString(),
      settledBillableCostUnits: "0",
      state: "released",
      reservation: "released",
      releaseRequested,
    });
    record.posted = true;
    if (unused) {
      const admittedQuota = store.quotaByBinding.get(billingKey(record.pins));
      for (const [kind, units] of Object.entries(record.quotaHold))
        adjustQuota(admittedQuota, kind, units, label);
    }
    post(-1, -gross, settled);
    counters.ledgerReleases++;
  }

  function startCleanup(record, vendorId) {
    amend(record.snapshot, { state: "release_pending", vendorId, releaseRequested: true });
    record.cleanupCommand = { vendorId, dispatched: false };
  }

  function sendCleanup(record, label) {
    const { cleanupCommand: command, snapshot, pins } = record;
    if (
      !command ||
      command.dispatched ||
      snapshot.cleanup === "confirmed" ||
      !isDeepStrictEqual(pins, providerPins(store.provider))
    )
      return;
    compare(command.vendorId, snapshot.vendorId, `${label} bound cleanup target`);
    command.dispatched = true;
    counters.vendorCleanupCalls++;
  }

  function requestRelease(record, label) {
    const { snapshot } = record;
    switch (snapshot.state) {
      case "reserved":
        requireThat(!record.dispatched, `${label}: cannot cancel a possibly sent allocation`);
        close(record, label, { unused: true, releaseRequested: true });
        break;
      case "allocating":
      case "unknown":
        amend(snapshot, { releaseRequested: true });
        break;
      case "allocated":
        startCleanup(record, snapshot.vendorId);
        break;
    }
  }

  function transition(step, label) {
    const { action, target, quoteId, at = clock } = step;
    requireThat(reached(at, clock), `${label}: time moved backwards`);
    clock = at;
    if (action === "restart") store = structuredClone(store);
    const { allocations, latestQuote, quotes, usage, provider, quotaByBinding } = store;
    const record = allocations.get(target);
    const snapshot = record?.snapshot;
    const result = (outcome, allocation = null, reasonCodes = []) => ({
      result: outcome,
      reasonCodes,
      allocation,
    });
    if (action === "observe") return snapshot ? result("current", snapshot) : result("NOT_FOUND");
    if (snapshot) {
      if (
        (action === "reconcile" || action === "release") &&
        step.expectedRevision !== undefined &&
        BigInt(step.expectedRevision) !== BigInt(snapshot.revision)
      )
        return result("STALE_REVISION");
      if (
        action === "dispatch" &&
        snapshot.state === "reserved" &&
        !isDeepStrictEqual(record.pins, providerPins(provider))
      )
        return result("QUOTE_MISMATCH");
      if (
        action === "reconcile" &&
        step.reconcileAs !== "unknown" &&
        (!matchesOperation(record, step) ||
          (step.reconcileAs === "allocated" && !matchesResource(record, step)))
      )
        return result("QUOTE_MISMATCH");
      if (action === "cleanupObservation" && !matchesObservation(record, step.observation))
        return result("current", snapshot);
    }
    // All holds share these scopes. Sweep possible vendor exposure before admission,
    // independently of the intent named by the action.
    for (const { snapshot: held, dispatched } of allocations.values()) {
      if (
        dispatched &&
        held.reservation === "held" &&
        held.cleanup !== "confirmed" &&
        reached(at, held.cleanupDeadlineAt)
      ) {
        suspend();
        break;
      }
    }
    const decisionAt = (expiry, pricing) =>
      evaluate(
        {
          ...input,
          provider,
          usage,
          evaluatedAt: at,
          existingQuoteExpiresAt: expiry,
        },
        label,
        undefined,
        pricing,
        releasedTaskExposure(label),
      );
    if (action === "markTaskAccountingUnavailable") {
      requireThat(
        step.metric === "duration" || step.metric === "cost",
        `${label}: task accounting metric must be duration or cost`,
      );
      store.unavailableTaskAccounting.add(step.metric);
      return result("facts_updated");
    }
    if (action === "consumeSharedQuota") {
      requireThat(
        dimensions.includes(step.dimension) && step.quotaUnits !== undefined,
        `${label}: missing quota consumption`,
      );
      adjustQuota(provider.includedQuota, step.dimension, -BigInt(step.quotaUnits), label);
      return result("facts_updated");
    }
    if (action === "replaceProviderPins") {
      const key = billingKey(step.providerPins);
      if (!quotaByBinding.has(key)) {
        requireThat(step.replacementQuota, `${label}: missing quota facts for new billing binding`);
        quotaByBinding.set(key, structuredClone(step.replacementQuota));
      } else {
        requireThat(
          !step.replacementQuota,
          `${label}: cannot reseed quota for a known billing binding`,
        );
      }
      Object.assign(provider, step.providerPins, { includedQuota: quotaByBinding.get(key) });
      return result("facts_updated");
    }
    if (action === "quote") {
      requireThat(quoteId, `${label}: quote requires quoteId`);
      const previous = latestQuote.get(target);
      if (previous && (record || !reached(at, previous.expiry))) {
        compare(quoteId, previous.id, `${label} replayed quote ID`);
        return result("allowed");
      }
      const decision = decisionAt();
      if (!decision.allowed) return result("denied", null, decision.reasonCodes);
      requireThat(!quotes.has(quoteId), `${label}: reused quoteId ${quoteId}`);
      const quote = {
        id: quoteId,
        target,
        expiry: decision.reservation.quoteExpiresAt,
        pins: providerPins(provider),
        quota: structuredClone(provider.includedQuota),
        noOverageControl: provider.noOverageControl,
      };
      quotes.set(quoteId, quote);
      latestQuote.set(target, quote);
      return result("allowed");
    }
    if (action === "allocate") {
      requireThat(quoteId, `${label}: allocate requires quoteId`);
      if (record) {
        if (record.quoteId !== quoteId) return result("INTENT_CONFLICT");
        if (snapshot.state === "reserved" && reached(at, snapshot.expiresAt))
          requestRelease(record, label);
        return result("accepted", snapshot);
      }
      const quote = quotes.get(quoteId);
      if (quote?.target !== target) return result("QUOTE_MISMATCH");
      if ([...allocations.values()].some((item) => item.snapshot.state !== "released")) {
        return result("INTENT_CONFLICT");
      }
      if (!isDeepStrictEqual(quote.pins, providerPins(provider))) return result("QUOTE_MISMATCH");
      const pricing = price(provider, label);
      const decision = decisionAt(quote.expiry, pricing);
      if (!decision.allowed) return result("denied", null, decision.reasonCodes);
      if (
        !isDeepStrictEqual(quote.quota, provider.includedQuota) ||
        quote.noOverageControl !== provider.noOverageControl
      )
        return result("QUOTE_MISMATCH");
      const { expiresAt, cleanupDeadlineAt } = decision.reservation;
      const serial = allocations.size + 1;
      const reserved = {
        allocationId: `allocation_${serial}`,
        reservationId: `reservation_${serial}`,
        operationId: `operation_${serial}`,
        vendorIdempotencyKey: `vendor_key_${serial}`,
        revision: "1",
        expiresAt,
        cleanupDeadlineAt,
        state: "reserved",
        reservation: "held",
        releaseRequested: false,
        vendorId: null,
        ...pendingCleanup,
        cleanup: "not_required",
        reasonCode: null,
      };
      const gross = BigInt(decision.reservation.grossCostUnits);
      allocations.set(target, {
        snapshot: reserved,
        quoteId,
        gross,
        durationMinutes: decision.reservation.durationMinutes,
        pins: quote.pins,
        quotedQuota: quote.quota,
        noOverageControl: quote.noOverageControl,
        quotaHold: pricing.quotaHold,
        ownedVolumeCount: provider.ownedPersistentVolumes,
        dispatched: false,
        posted: false,
      });
      for (const [kind, units] of Object.entries(pricing.quotaHold))
        adjustQuota(provider.includedQuota, kind, -units, label);
      post(1, gross, 0n);
      return result("accepted", reserved);
    }
    if (!snapshot) return result("NOT_FOUND");
    if (
      (["dispatch", "expire", "restart", "timeout", "reconcile"].includes(action) ||
        (action === "cleanupObservation" && snapshot.state !== "allocated")) &&
      reached(at, snapshot.expiresAt)
    )
      requestRelease(record, label);
    const ambiguous = snapshot.state === "allocating" || snapshot.state === "unknown";
    switch (action) {
      case "dispatch":
        if (snapshot.state === "reserved") {
          requireThat(
            !record.dispatched && snapshot.reservation === "held",
            `${label}: dispatch requires one previously held reservation`,
          );
          amend(snapshot, { state: "allocating", cleanup: "pending" });
          record.dispatched = true;
          counters.vendorAllocateCalls++;
        }
        break;
      case "timeout":
      case "restart":
        if (snapshot.state === "allocating") amend(snapshot, { state: "unknown" });
        break;
      case "release":
        requestRelease(record, label);
        break;
      case "reconcile":
        requireThat(step.reconcileAs, `${label}: reconcile requires reconcileAs evidence`);
        if (step.reconcileAs === "allocated") {
          requireThat(step.vendorId, `${label}: allocated evidence requires vendorId`);
          if (ambiguous) {
            if (snapshot.releaseRequested) startCleanup(record, step.vendorId);
            else amend(snapshot, { state: "allocated", vendorId: step.vendorId });
          }
        } else if (ambiguous && step.reconcileAs === "not_allocated")
          close(record, label, { unused: true });
        break;
      case "cleanupObservation": {
        if (!["allocated", "release_pending", "quarantined"].includes(snapshot.state)) break;
        const evidence = applyEvidence(
          snapshot,
          input.request.providerId,
          record.ownedVolumeCount,
          step.observation,
          label,
        );
        if (evidence === snapshot) break;
        const reasonCode = settlementViolation(evidence, record.gross);
        const state =
          snapshot.state === "allocated" ? "allocated" : settlementOutcome(evidence, reasonCode);
        if (reasonCode) {
          const newBillable =
            snapshot.settledBillableCostUnits === null && evidence.settledBillableCostUnits !== null
              ? BigInt(evidence.settledBillableCostUnits)
              : 0n;
          suspend(newBillable);
        }
        if (state === "released") close(record, label, { evidence });
        else amend(snapshot, { ...evidence, state, reasonCode });
        break;
      }
      case "expire":
        break;
      default:
        throw new Error(`${label}: unexpected action ${action}`);
    }
    if (step.crashBeforeCleanupSend) {
      requireThat(
        record.cleanupCommand && !record.cleanupCommand.dispatched,
        `${label}: no unsent cleanup command at simulated crash`,
      );
    } else {
      sendCleanup(record, label);
    }
    return result("current", snapshot);
  }

  return (step, expected, label) => {
    const { vendorAllocateCalls, ledgerReleases } = counters;
    const before = store.allocations.get(step.target)?.snapshot.reservation;
    const actual = transition(step, label);
    if (step.action !== "dispatch") {
      compare(
        counters.vendorAllocateCalls,
        vendorAllocateCalls,
        `${label} unexpected vendor allocate`,
      );
    }
    if (
      (step.action === "timeout" || step.action === "restart") &&
      before &&
      actual.allocation?.state !== "released"
    ) {
      compare(actual.allocation?.reservation, before, `${label} reservation retention`);
      compare(counters.ledgerReleases, ledgerReleases, `${label} ledger retention`);
    }
    const { usageInEachScope, entitlementQuota = [], ...expectedResult } = expected;
    compare({ ...actual, ...counters }, expectedResult, label);
    for (const scope of scopes)
      compare(store.usage[scope], usageInEachScope, `${label} ${scope} usage`);
    for (const { billingBinding, remainingByKind } of entitlementQuota) {
      const key = billingKey(billingBinding);
      compare(
        store.quotaByBinding.get(key)?.remainingByKind,
        remainingByKind,
        `${label} quota ${key}`,
      );
    }
  };
}

const apiPrefix = "/v1/worker-capacity/compute";
const allocationPath = `${apiPrefix}/allocations/{allocationId}`;
const routes = [
  ["post", `${apiPrefix}/quotes`, "quote", "QuoteRequest", "QuoteDecision", ["INTENT_CONFLICT"]],
  [
    "post",
    `${apiPrefix}/allocations`,
    "allocate",
    "AllocateRequest",
    "AllocationDecision",
    ["INTENT_CONFLICT", "QUOTE_MISMATCH"],
  ],
  ["get", allocationPath, "observe", null, "Allocation", []],
  [
    "post",
    `${allocationPath}/reconcile`,
    "reconcile",
    "AllocationActionRequest",
    "Allocation",
    ["STALE_REVISION", "QUOTE_MISMATCH"],
  ],
  [
    "post",
    `${allocationPath}/release`,
    "release",
    "AllocationActionRequest",
    "Allocation",
    ["STALE_REVISION"],
  ],
];
const schemaRef = (name) => `#/components/schemas/${name}`;

function verifyOpenApi(api) {
  compare(api.openapi, "3.1.0", "OpenAPI version");
  compare(api.info?.version, "1.0.0", "OpenAPI info.version");
  compare(Object.keys(api.paths).length, routes.length, "OpenAPI path count");
  const { schemas, securitySchemes } = api.components;
  compare(securitySchemes?.workloadIdentity?.type, "mutualTLS", "workload identity security type");
  const methods = new Set(["get", "put", "post", "delete", "options", "head", "patch", "trace"]);
  const operations = Object.values(api.paths).flatMap((item) =>
    Object.keys(item).filter((key) => methods.has(key)),
  );
  compare(operations.length, routes.length, "OpenAPI operation count");
  const operationIds = new Set();
  const commonProblems = Object.keys(problemStatuses).filter(
    (code) => problemStatuses[code] !== 409,
  );
  const responsesByCode = new Map();
  for (const [method, path, permission, request, response, conflicts] of routes) {
    const label = `${method.toUpperCase()} ${path}`;
    const operation = api.paths[path]?.[method];
    requireThat(operation, `missing ${label}`);
    const { operationId } = operation;
    requireThat(
      typeof operationId === "string" && operationId.trim() && !operationIds.has(operationId),
      `${label}: missing or duplicate operationId ${operationId}`,
    );
    operationIds.add(operationId);
    const security = operation.security ?? api.security;
    requireThat(
      security?.length && security.every((item) => isDeepStrictEqual(item.workloadIdentity, [])),
      `${label}: workloadIdentity must be required for every security alternative`,
    );
    compare(
      operation["x-required-permission"],
      `worker-capacity.compute.${permission}`,
      `${label} permission`,
    );
    if (request) {
      compare(operation.requestBody?.required, true, `${label} required request body`);
      compare(
        operation.requestBody?.content?.["application/json"]?.schema?.$ref,
        schemaRef(request),
        `${label} request schema`,
      );
    } else {
      requireThat(!operation.requestBody, `${label}: observe must not take a body`);
    }
    const codes = [];
    for (const [status, definition] of Object.entries(operation.responses)) {
      const entry = definition.$ref ? resolveRef(api, definition.$ref) : definition;
      if (status === "200") {
        compare(
          entry.content?.["application/json"]?.schema?.$ref,
          schemaRef(response),
          `${label} response schema`,
        );
        continue;
      }
      const problem = entry.content?.["application/problem+json"]?.schema;
      compare(problem?.$ref, schemaRef("Problem"), `${label} HTTP ${status} Problem schema`);
      compare(problem.properties?.status?.const, Number(status), `${label} Problem HTTP status`);
      const allowedCodes = problem.properties?.code?.["x-known-enum-values"];
      requireThat(allowedCodes?.length, `${label} HTTP ${status}: missing Problem codes`);
      for (const code of allowedCodes) {
        compare(problemStatuses[code], Number(status), `${label} Problem ${code} HTTP status`);
        codes.push(code);
        const definitions = responsesByCode.get(code) ?? [];
        definitions.push(problem);
        responsesByCode.set(code, definitions);
      }
    }
    requireThat(operation.responses["200"], `${label}: missing HTTP 200 response`);
    compare(codes.sort(), [...commonProblems, ...conflicts].sort(), `${label} Problem codes`);
  }
  for (const name of ["QuoteRequest", "AllocateRequest", "AllocationActionRequest", "Repository"]) {
    const schema = schemas[name];
    compare(schema?.additionalProperties, false, `${name} must be closed`);
    for (const scope of ["tenantId", "workspaceId"]) {
      requireThat(!Object.hasOwn(schema.properties, scope), `${name} exposes ${scope}`);
    }
  }
  compare(
    schemas.QuoteRequest.properties.repository.$ref,
    schemaRef("Repository"),
    "QuoteRequest repository schema",
  );
  for (const name of [
    "Quote",
    "Allocation",
    "Decision",
    "Reservation",
    "CostBreakdown",
    "Problem",
  ]) {
    requireThat(
      schemas[name]?.type === "object" && (schemas[name].additionalProperties ?? true) === true,
      `${name}: response must allow additive properties`,
    );
  }
  compare(schemas.UtcTimestamp?.format, "date-time", "OpenAPI UTC timestamp format");
  compare(schemas.UtcTimestamp?.pattern, "Z$", "OpenAPI UTC timestamp pattern");
  compare(
    [...schemas.ProviderId["x-known-enum-values"]].sort(),
    [...providerIds].sort(),
    "OpenAPI known provider IDs",
  );
  for (const name of ["ProviderId", "DecisionReason"]) {
    validate(api, schemas[name], "future_value", `${name} must accept future values`);
  }
  compare(
    schemas.CostLine.properties.kind["x-known-enum-values"],
    dimensions,
    "known cost dimensions",
  );
  compare(
    schemas.Allocation.properties.reasonCode["x-known-enum-values"],
    [overrun, paidSpend],
    "known allocation reasons",
  );
  return { paths: Object.keys(api.paths).length, operations: operations.length, responsesByCode };
}

function verifyWireExamples(api, input, decision) {
  const { schemas } = api.components;
  const { request, provider, evaluatedAt } = input;
  const { issueId, leaseId, intentId, providerId } = request;
  const {
    grossCostUnits,
    includedCostUnits,
    billableCostUnits,
    durationMinutes,
    quoteExpiresAt,
    expiresAt,
    cleanupDeadlineAt,
  } = decision;
  const selector = { issueId, leaseId, intentId };
  const additiveField = { futureField: true };
  const cost = {
    grossCostUnits,
    includedCostUnits,
    billableCostUnits,
    lines: provider.costLines.map(({ storageBasis, ...line }) => ({ ...line, ...additiveField })),
    ...additiveField,
  };
  const quote = {
    quoteId: "quote_wire",
    ...selector,
    providerId,
    durationMinutes,
    cost,
    quoteExpiresAt,
    ...additiveField,
  };
  const allocation = {
    allocationId: "allocation_wire",
    ...selector,
    providerId,
    operationId: "operation_wire",
    vendorIdempotencyKey: "vendor_key_wire",
    vendorId: null,
    state: "future_state",
    revision: "9007199254740993",
    reservation: {
      reservationId: "reservation_wire",
      state: "held",
      durationMinutes,
      heldAt: evaluatedAt,
      expiresAt,
      cleanupDeadlineAt,
      releasedAt: null,
      cost,
      ...additiveField,
    },
    cleanup: "pending",
    settlement: "pending",
    settledCostUnits: null,
    settledBillableCostUnits: null,
    reasonCode: "future_reason",
    createdAt: evaluatedAt,
    updatedAt: evaluatedAt,
    lastObservedAt: null,
    releaseRequestedAt: null,
    ...additiveField,
  };
  const allowed = { reasonCodes: [], evaluatedAt, ...additiveField };
  const denied = { ...allowed, outcome: "denied", reasonCodes: ["future_policy_reason"] };
  for (const [name, value] of Object.entries({
    QuoteRequest: request,
    AllocateRequest: { ...selector, quoteId: quote.quoteId },
    AllocationActionRequest: { issueId, leaseId, expectedRevision: allocation.revision },
    QuoteDecision: { ...allowed, outcome: "allowed", quote },
    AllocationDecision: { ...allowed, outcome: "accepted", allocation },
  }))
    validate(api, schemas[name], value, `${name} wire probe`);

  validate(api, schemas.QuoteDecision, { ...denied, quote: null }, "future decision reason probe");
  validate(
    api,
    schemas.CostLine,
    { ...cost.lines[0], kind: "future_dimension" },
    "future cost dimension probe",
  );
  for (const state of ["allocated", "quarantined"])
    validate(
      api,
      schemas.Allocation,
      {
        ...allocation,
        state,
        vendorId: "vendor_wire",
        cleanup: state === "allocated" ? "pending" : "confirmed",
        reasonCode: paidSpend,
        settlement: "confirmed",
        settledCostUnits: "40000",
        settledBillableCostUnits: "1",
      },
      `${state} paid settlement wire probe`,
    );

  const without = (object, key) =>
    Object.fromEntries(Object.entries(object).filter(([name]) => name !== key));
  for (const [name, value] of [
    [
      "QuoteDecision",
      {
        ...allowed,
        outcome: "allowed",
        quote: { ...quote, quoteExpiresAt: quoteExpiresAt.replace(/Z$/, "+00:00") },
      },
    ],
    [
      "AllocationDecision",
      { ...allowed, outcome: "accepted", allocation: { ...allocation, createdAt: "yesterday" } },
    ],
    ["Allocation", without(allocation, "settledBillableCostUnits")],
    ["Allocation", { ...allocation, settledBillableCostUnits: 1 }],
    ["Allocation", { ...allocation, settlement: "confirmed" }],
    ["Reservation", without(allocation.reservation, "expiresAt")],
    ["Reservation", without(allocation.reservation, "cleanupDeadlineAt")],
    ["Reservation", { ...allocation.reservation, cleanupDeadlineAt: "2026-12-17T10:00:00+00:00" }],
    ["QuoteRequest", { ...request, tenantId: "untrusted" }],
    ["AllocateRequest", { ...selector, quoteId: quote.quoteId, workspaceId: "untrusted" }],
    ["AllocationActionRequest", { issueId, leaseId, workspaceId: "untrusted" }],
    [
      "AllocationActionRequest",
      {
        issueId,
        leaseId,
        billingBinding: providerPins(provider),
        operationId: allocation.operationId,
      },
    ],
  ]) {
    requireThat(
      schemaIssue(api, schemas[name], value, name),
      `${name}: accepted an invalid wire probe`,
    );
  }
}

function verifyProblems(api, catalogs, responsesByCode) {
  const { Problem } = api.components.schemas;
  const examples = catalogs.flatMap((catalog) => catalog.examples);
  compare(
    examples.map(({ code }) => code).sort(),
    Object.keys(problemStatuses).sort(),
    "Problem fixture codes",
  );
  for (const problem of examples) {
    const { code, status } = problem;
    compare(status, problemStatuses[code], `Problem ${code} status`);
    for (const key of Object.keys(problem)) {
      requireThat(
        ["type", "title", "status", "code", "detail"].includes(key),
        `Problem ${code}: protected field ${key}`,
      );
    }
    for (const schema of responsesByCode.get(code))
      validate(api, schema, problem, `Problem ${code}`);
  }
  const notFound = examples.find(({ code }) => code === "NOT_FOUND");
  validate(
    api,
    Problem,
    { ...notFound, code: "FUTURE_CODE", futureField: true },
    "additive Problem probe",
  );
  const scopeCases = catalogs.flatMap((catalog) => catalog.scopeCases);
  compare(
    scopeCases.map(({ input }) => `${input.selector}/${input.relation}`).sort(),
    ["allocation", "issue", "lease"].flatMap((selector) => [
      `${selector}/absent`,
      `${selector}/foreign`,
    ]),
    "scoped NOT_FOUND cases",
  );
  for (const { input, expected } of scopeCases) {
    compare(expected, notFound, `scoped ${input.selector}/${input.relation} Problem`);
  }
  return examples.length;
}

const officialReferences = {
  "docs.oracle.com": [
    "/en-us/iaas/Content/FreeTier/freetier_topic-Always_Free_Resources.htm",
    "/en-us/iaas/Content/Compute/Tasks/terminatinginstance.htm",
    "/en-us/iaas/Content/Compute/Tasks/resource-billing-stopped-instances.htm",
  ],
  "www.oracle.com": ["/cloud/networking/"],
  "docs.docker.com": [
    "/sandboxes/",
    "/sandboxes/local-and-cloud/",
    "/sandboxes/lifecycle/",
    "/subscription-billing/plans/docker-sandboxes/",
    "/sandboxes-cli/cloud/usage/",
    "/sandboxes-cli/cloud/usage/#use-persistent-volumes",
    "/sandboxes-cli/cloud/lifetimes/",
    "/sandboxes/network-access/",
    "/sandboxes/credentials/",
    "/sandboxes/security/",
    "/sandboxes-api/",
  ],
  "docs.github.com": [
    "/en/billing/concepts/product-billing/github-codespaces",
    "/en/codespaces/about-codespaces/what-are-codespaces",
    "/en/codespaces/about-codespaces/understanding-the-codespace-lifecycle",
    "/en/codespaces/developing-in-a-codespace/creating-a-codespace-for-a-repository",
    "/en/codespaces/developing-in-a-codespace/deleting-a-codespace",
    "/en/codespaces/managing-codespaces-for-your-organization/restricting-access-to-machine-types",
    "/en/codespaces/managing-codespaces-for-your-organization/restricting-the-idle-timeout-period",
    "/en/codespaces/managing-codespaces-for-your-organization/restricting-the-retention-period-for-codespaces",
    "/en/codespaces/setting-up-your-project-for-codespaces/configuring-dev-containers/setting-a-minimum-specification-for-codespace-machines",
    "/en/rest/codespaces/codespaces",
    "/en/authentication/keeping-your-account-and-data-secure/managing-your-personal-access-tokens",
  ],
  "developers.cloudflare.com": [
    "/sandbox/",
    "/sandbox/concepts/lifetime/",
    "/sandbox/concepts/security/",
    "/containers/platform/pricing/",
  ],
  "upstash.com": [
    ...["how-it-works", "ephemeral-box", "pricing", "keep-alive", "security"].map(
      (page) => `/docs/box/overall/${page}`,
    ),
    "/pricing/box",
  ],
};

function headings(markdown) {
  const slugs = new Set();
  const prose = markdown.replace(/^([`~]{3,})[^\n]*\n[\s\S]*?^\1[ \t]*$/gm, "");
  for (const [, heading] of prose.matchAll(/^ {0,3}#{1,6}[ \t]+(.+?)\s*#*\s*$/gm)) {
    const slug = heading
      .trim()
      .toLowerCase()
      .replace(/[^\p{L}\p{N}\s_-]/gu, "")
      .replace(/\s/g, "-");
    let unique = slug;
    for (let suffix = 1; slugs.has(unique); suffix++) unique = `${slug}-${suffix}`;
    slugs.add(unique);
  }
  return slugs;
}

function verifyReadme(readme, reasonOrder, fixtureNames) {
  const table = [...readme.matchAll(/^\|\s*(\d+)\s*\|\s*`([^`]+)`\s*\|/gm)];
  compare(
    table.map(([, order]) => Number(order)),
    reasonOrder.map((_, index) => index + 1),
    "README rule numbering",
  );
  compare(
    table.map(([, , code]) => code),
    reasonOrder,
    "README decision rule order",
  );
  const providerSection = readme
    .split("## Provider eligibility and reference status\n")[1]
    ?.split("\n### ")[0];
  const rows = [
    ...(providerSection ?? "").matchAll(/^\|\s*`([^`]+)`\s*\|\s*(Supported|Candidate)\b/gm),
  ];
  compare(rows.length, providerIds.length, "README provider table row count");
  compare(
    new Map(rows.map(([, id, status]) => [id, status])),
    new Map(providerIds.map((id) => [id, deletionProofs.has(id) ? "Supported" : "Candidate"])),
    "README supported/candidate table",
  );
  const normalizedReadme = readme.replace(/\s+/gu, " ");
  for (const phrase of [
    "zero paid allowance",
    'paidAllowanceCostUnits: "0"',
    "Future OMP smoke protocol and separate authorization",
    "Official Oracle terms cited as of 2026-12-26",
    "A1 home-region shape limits (excluding Chuncheon)",
    "1,500 OCPU-hours and 9,000 GB-hours monthly",
    "200 GB of combined home-region boot/block volume storage",
    "five combined backups",
    "possible idle reclamation",
    "actual billable volume size",
    "public egress limits",
    "official published contract citations, not live verification",
    "Published limits do not establish tenant entitlement, remaining allowance, regional capacity, or settlement.",
    "node docs/contracts/worker-capacity/v1/compute/verify.mjs",
  ]) {
    requireThat(normalizedReadme.includes(phrase), `README is missing ${phrase}`);
  }
  const local = new Set();
  const external = new Set();
  let linkCount = 0;
  for (const [, link] of readme.matchAll(/\]\(<?([^\s)>]+)>?(?:\s+"[^"]*")?\)/g)) {
    linkCount++;
    if (/^(?:[a-z][a-z\d+.-]*:|\/\/)/i.test(link)) {
      requireThat(
        /^https:\/\/[^/?#]+/.test(link) && validFormat(link, "uri"),
        `README link must be valid HTTPS: ${link}`,
      );
      const url = new URL(link);
      requireThat(
        url.hostname && !url.username && !url.password,
        `invalid README HTTPS link: ${link}`,
      );
      external.add(link);
      continue;
    }
    const target = new URL(link.startsWith("#") ? `README.md${link}` : link, directory);
    const anchor = decodeURIComponent(target.hash.slice(1));
    target.hash = "";
    target.search = "";
    try {
      const content = readFileSync(target, "utf8");
      if (anchor) requireThat(headings(content).has(anchor), `missing heading #${anchor}`);
    } catch (error) {
      throw new Error(`README link ${link}: ${error.message}`);
    }
    local.add(target.href);
  }
  for (const [host, paths] of Object.entries(officialReferences)) {
    for (const path of paths) {
      const url = `https://${host}${path}`;
      requireThat(external.has(url), `README is missing official reference ${url}`);
    }
  }
  for (const name of ["openapi.yaml", "decision.schema.json", ...fixtureNames]) {
    requireThat(local.has(new URL(name, directory).href), `README must link to ${name}`);
  }
  return linkCount;
}

function main() {
  const schema = parseFile("decision.schema.json", JSON.parse);
  compare(schema.$schema, "https://json-schema.org/draft/2020-12/schema", "fixture schema draft");
  compare(schema.$id, fixtureId, "fixture schema ID");
  const required = new Map([
    ["example-decisions-allowed.json", "decisionBatch"],
    ["example-decisions-denied.json", "decisionBatch"],
    ["example-lifecycle-reservation.json", "lifecycleReservation"],
    ["example-cleanup-settlement.json", "cleanupSettlementMatrix"],
    ["example-problems.json", "problemCatalog"],
  ]);
  const fixtureNames = readdirSync(directory)
    .filter((name) => /^example-.+\.json$/.test(name))
    .sort();
  for (const name of required.keys())
    requireThat(fixtureNames.includes(name), `missing fixture ${name}`);
  const fixtures = new Map();
  for (const name of fixtureNames) {
    const fixture = parseFile(name, JSON.parse);
    validate(schema, schema, fixture, name);
    if (required.has(name)) compare(fixture.kind, required.get(name), `${name} kind`);
    fixtures.set(name, fixture);
  }
  const ofKind = (kind) => [...fixtures.values()].filter((fixture) => fixture.kind === kind);
  const cases = ofKind("decisionBatch").flatMap((batch) => batch.cases);
  const resolve = inputResolver(schema, cases);
  const api = parseFile("openapi.yaml", parse);
  const { schemas } = api.components;
  const coveredCodes = new Set();
  const coveredProviders = new Set();
  const readme = read("README.md");
  const reasonOrder = schemas.DecisionReason["x-known-enum-values"];
  const { paths, operations, responsesByCode } = verifyOpenApi(api);
  const readmeLinks = verifyReadme(readme, reasonOrder, fixtureNames);
  let checkOrder = (order) => {
    compare(reasonOrder, order, "OpenAPI known decision reasons and order");
    checkOrder = undefined;
  };
  let allowed = 0;
  const allowedModes = new Set();
  for (const [name, fixture] of fixtures) {
    if (fixture.kind !== "decisionBatch") continue;
    for (const { id, input, expected } of fixture.cases) {
      const label = `${name} ${id}`;
      const resolved = resolve(input, label);
      validate(api, schemas.QuoteRequest, resolved.request, `${label} wire request`);
      const actual = evaluate(resolved, label, checkOrder, undefined, {
        durationMinutes: 0,
        costUnits: 0n,
      });
      if (name === "example-decisions-allowed.json") compare(actual.allowed, true, label);
      if (name === "example-decisions-denied.json") compare(actual.allowed, false, label);
      compare(actual, expected, label);
      coveredProviders.add(resolved.request.providerId);
      for (const code of actual.reasonCodes) coveredCodes.add(code);
      if (actual.allowed) {
        if (++allowed === 1) verifyWireExamples(api, resolved, actual.reservation);
        allowedModes.add(`${resolved.request.providerId}/${resolved.provider.mode}`);
      }
    }
  }
  compare([...coveredCodes].sort(), [...reasonOrder].sort(), "decision fixture reason coverage");
  compare(
    [...allowedModes].sort(),
    Object.entries(providerRules)
      .flatMap(([id, { modes }]) => modes.map((mode) => `${id}/${mode}`))
      .sort(),
    "allowed provider mode coverage",
  );
  for (const providerId of providerIds) {
    requireThat(coveredProviders.has(providerId), `no decision fixture for ${providerId}`);
  }
  const scenarios = ofKind("lifecycleReservation").flatMap((fixture) => fixture.scenarios);
  let steps = 0;
  let foreignQuoteProbes = 0;
  for (const scenario of indexed(scenarios, "lifecycle scenarios").values()) {
    const label = `lifecycle ${scenario.id}`;
    const input = resolve(scenario.input, label);
    validate(api, schemas.QuoteRequest, input.request, `${label} wire request`);
    // Foreign scope data is populated in the fixture, but never available to allocation lookup.
    const foreignQuotes = indexed(scenario.input.foreignQuotes ?? [], `${label} foreign quotes`);
    const foreignOutcomes = new Map();
    const run = lifecycle(input, scenario.input.foreignQuotes ?? []);
    for (const [index, { input, expected }] of scenario.steps.entries()) {
      const foreign = foreignQuotes.get(input.quoteId);
      if (foreign) {
        requireThat(input.action !== "quote", `${label}: foreign quote also seeded locally`);
        const outcomes = foreignOutcomes.get(foreign.id) ?? new Set();
        outcomes.add(expected.result);
        foreignOutcomes.set(foreign.id, outcomes);
        requireThat(
          input.action !== "allocate" ||
            input.target === foreign.target ||
            expected.result === "INTENT_CONFLICT",
          `${label}: foreign quote lookup crossed into allocation first-allocation comparison`,
        );
      }
      run(input, expected, `${label} #${index + 1} ${input.action} ${input.target}`);
      steps++;
    }
    for (const [id, outcomes] of foreignOutcomes) {
      requireThat(
        outcomes.has("QUOTE_MISMATCH"),
        `${label}: foreign quote ${id} mismatch not proved`,
      );
      requireThat(
        outcomes.has("INTENT_CONFLICT"),
        `${label}: foreign quote ${id} accepted-replay conflict not proved`,
      );
      foreignQuoteProbes++;
    }
    compare(foreignOutcomes.size, foreignQuotes.size, `${label} exercised foreign quotes`);
  }
  requireThat(foreignQuoteProbes > 0, "missing lifecycle probe with an existing foreign quote");
  const rows = ofKind("cleanupSettlementMatrix").flatMap((fixture) => fixture.rows);
  verifyMatrix(rows);
  const problems = verifyProblems(api, ofKind("problemCatalog"), responsesByCode);
  console.log(
    `Validated ${paths} paths, ${operations} operations, ${cases.length} decisions (${allowed} allowed, ${cases.length - allowed} denied), ` +
      `${scenarios.length} lifecycle scenarios/${steps} steps, ${rows.length} cleanup rows, ` +
      `${problems} problems, and ${readmeLinks} README links.`,
  );
}

try {
  main();
} catch (error) {
  console.error(
    `Compute contract verification failed: ${error.message.replace(/\s*\r?\n\s*/g, " ")}`,
  );
  process.exitCode = 1;
}
