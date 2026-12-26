import { describe, expect, test } from "bun:test";
import { type BasketSaveDeps, performBasketSave } from "./basket";
import {
  CommerceHttpError,
  CommerceInvalidResponseError,
  CommerceUnavailableError,
} from "./problems";

const basket = {
  selection: { offerId: "postgres-dedicated-monthly", addOnCodes: ["replicaReadAccess"] },
  revision: 3,
  total: { amountMinor: 3500, currency: "USD" },
};

const identity = { accessToken: "server-token", scope: "displayed-scope" };
const getIdentity = async () => identity;
const save = { scope: identity.scope, selection: basket.selection, expectedRevision: 2 };
const clear = { scope: identity.scope, selection: null, expectedRevision: 2 };

function harness(resolveIdentity: BasketSaveDeps["getIdentity"] = getIdentity) {
  let authCalls = 0;
  const calls: Parameters<BasketSaveDeps["putBasket"]>[] = [];
  const deps: BasketSaveDeps = {
    getIdentity: () => {
      authCalls++;
      return resolveIdentity();
    },
    putBasket: async (accessToken, input) => {
      calls.push([accessToken, input]);
      return input.selection === null
        ? { selection: null, revision: 3, total: null }
        : { ...basket, extra: "ignored" };
    },
  };
  return { deps, calls, authCalls: () => authCalls };
}

describe("basket input", () => {
  test("accepts creating a first selection at revision zero", async () => {
    const { deps, calls } = harness();
    const input = {
      selection: {
        offerId: "postgres-shared-monthly",
        addOnCodes: ["replicaReadAccess"],
      },
      expectedRevision: 0,
    };
    const result = await performBasketSave(deps, { ...input, scope: identity.scope });
    expect(result.status).toBe(200);
    expect(calls).toStrictEqual([[identity.accessToken, input]]);
  });

  test("rejects missing or invalid scope before auth or gateway for save and clear", async () => {
    const { deps, calls, authCalls } = harness();
    for (const selection of [basket.selection, null]) {
      const input = { selection, expectedRevision: 2 };
      for (const candidate of [
        input,
        { ...input, scope: null },
        { ...input, scope: 42 },
        { ...input, scope: "" },
        { ...input, scope: "s".repeat(513) },
      ]) {
        expect(await performBasketSave(deps, candidate)).toEqual({
          status: 400,
          code: "invalid_request",
        });
      }
    }
    expect(authCalls()).toBe(0);
    expect(calls).toHaveLength(0);
  });

  test("rejects malformed selections, codes, duplicates and revisions before auth", async () => {
    const { deps, calls, authCalls } = harness();
    const valid = {
      scope: identity.scope,
      selection: { offerId: "postgres-shared-monthly", addOnCodes: [] },
      expectedRevision: 1,
    };
    for (const candidate of [
      null,
      [],
      { ...valid, expectedRevision: -1 },
      { ...valid, expectedRevision: 1.5 },
      { ...valid, expectedRevision: 4294967296 },
      { ...valid, selection: { offerId: "", addOnCodes: [] } },
      {
        ...valid,
        selection: { offerId: "postgres-shared-monthly", addOnCodes: ["bad code"] },
      },
      {
        ...valid,
        selection: {
          offerId: "postgres-shared-monthly",
          addOnCodes: ["replicaReadAccess", "replicaReadAccess"],
        },
      },
      {
        ...valid,
        selection: {
          offerId: "postgres-shared-monthly",
          addOnCodes: Array.from({ length: 21 }, (_, index) => `addOn${index}`),
        },
      },
    ]) {
      expect(await performBasketSave(deps, candidate)).toEqual({
        status: 400,
        code: "invalid_request",
      });
    }
    expect(authCalls()).toBe(0);
    expect(calls).toHaveLength(0);
  });

  test("requires a session with a usable token before writing", async () => {
    for (const session of [null, { ...identity, accessToken: " " }]) {
      const { deps, calls } = harness(async () => session);
      expect(await performBasketSave(deps, save)).toEqual({ status: 401, code: "unauthenticated" });
      expect(calls).toHaveLength(0);
    }
  });

  test("fails closed when the auth store is unavailable", async () => {
    const { deps, calls } = harness(async () => {
      throw new Error("auth store unavailable");
    });
    expect(await performBasketSave(deps, clear)).toEqual({
      status: 503,
      code: "dependency_unavailable",
    });
    expect(calls).toHaveLength(0);
  });

  test("rejects stale save and clear scopes before any gateway call", async () => {
    const { deps, calls, authCalls } = harness();
    for (const input of [save, clear]) {
      expect(await performBasketSave(deps, { ...input, scope: "another-scope" })).toEqual({
        status: 403,
        code: "forbidden",
      });
    }
    expect(authCalls()).toBe(2);
    expect(calls).toHaveLength(0);
  });

  test("re-derives the identity when the session changes between writes", async () => {
    let session = identity;
    const { deps, calls } = harness(async () => session);
    expect((await performBasketSave(deps, save)).status).toBe(200);
    session = { ...identity, scope: "rotated-scope" };
    expect(await performBasketSave(deps, { ...clear, expectedRevision: 3 })).toEqual({
      status: 403,
      code: "forbidden",
    });
    expect(calls).toHaveLength(1);
  });

  test("forwards only the validated selection and revision and returns the canonical basket", async () => {
    const { deps, calls } = harness();
    const result = await performBasketSave(deps, {
      ...save,
      accessToken: "browser-token",
      selection: { ...basket.selection, price: 1 },
    });

    expect(calls).toStrictEqual([
      [identity.accessToken, { selection: basket.selection, expectedRevision: 2 }],
    ]);
    expect(result).toEqual({
      status: 200,
      basket: {
        selection: {
          offerId: "postgres-dedicated-monthly",
          addOnCodes: ["replicaReadAccess"],
        },
        revision: 3,
        total: { amountMinor: 3500, currency: "USD" },
      },
    });
  });

  test("forwards only null and the revision on clear at the scope length limit", async () => {
    const scope = "s".repeat(512);
    const { deps, calls } = harness(async () => ({ ...identity, scope }));
    const result = await performBasketSave(deps, { ...clear, scope, extra: "ignored" });

    expect(calls).toStrictEqual([[identity.accessToken, { selection: null, expectedRevision: 2 }]]);
    expect(result).toEqual({ status: 200, basket: { selection: null, revision: 3, total: null } });
  });

  test("maps only recognised conflict and denial problems", async () => {
    const conflict = await performBasketSave(
      {
        getIdentity,
        putBasket: async () => {
          throw new CommerceHttpError(409, {
            status: 409,
            code: "stale_revision",
          });
        },
      },
      clear,
    );
    expect(conflict).toEqual({ status: 409, code: "stale_revision" });

    const unsupported = await performBasketSave(
      {
        getIdentity,
        putBasket: async () => {
          throw new CommerceHttpError(422, {
            status: 422,
            code: "unsupported_option",
          });
        },
      },
      clear,
    );
    expect(unsupported).toEqual({ status: 422, code: "unsupported_option" });

    const malformed = await performBasketSave(
      {
        getIdentity,
        putBasket: async () => {
          throw new CommerceHttpError(409, null);
        },
      },
      clear,
    );
    expect(malformed).toEqual({ status: 502 });
  });

  test("fails closed on invalid or unavailable responses", async () => {
    const invalid = await performBasketSave(
      {
        getIdentity,
        putBasket: async () => {
          throw new CommerceInvalidResponseError();
        },
      },
      clear,
    );
    expect(invalid).toEqual({ status: 502 });

    const unavailable = await performBasketSave(
      {
        getIdentity,
        putBasket: async () => {
          throw new CommerceUnavailableError();
        },
      },
      clear,
    );
    expect(unavailable).toEqual({ status: 503, code: "dependency_unavailable" });
  });
});
