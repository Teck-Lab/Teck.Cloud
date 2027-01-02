import { afterEach, describe, expect, it } from "bun:test";
import { cleanup, screen } from "@testing-library/react";
import { render } from "@/testing/render";
import { WorkQueueView } from "./work-queue-view";

afterEach(cleanup);

const NORTH = "a1b2c3d4-e5f6-4a7b-8c9d-0e1f2a3b4c5d";
const AWAITING = "c3d4e5f6-a7b8-4c9d-8e0f-2a3b4c5d6e7f";
const PAID_NOT_READY = "0a1b2c3d-4e5f-4a6b-8c7d-8e9f0a1b2c3d";
const TERMINAL = "1b2c3d4e-5f6a-4b7c-9d8e-9f0a1b2c3d4e";

function okResult() {
  return {
    kind: "ok" as const,
    items: [
      {
        organization: { tenantId: NORTH, displayName: "Example North" },
        order: {
          orderId: AWAITING,
          subscriptionId: null,
          status: "pendingApproval",
          createdAt: "2026-11-23T19:30:00Z",
          fulfillmentStatus: "awaitingEvidence",
        },
        queueStatus: "awaiting_approval",
      },
      {
        organization: { tenantId: NORTH, displayName: "Example North" },
        order: {
          orderId: PAID_NOT_READY,
          subscriptionId: null,
          status: "pendingReadiness",
          createdAt: "2026-11-23T19:15:00Z",
          fulfillmentStatus: "verifying",
        },
        queueStatus: "paid_not_ready",
      },
      {
        organization: { tenantId: NORTH, displayName: "Example North" },
        order: {
          orderId: TERMINAL,
          subscriptionId: "2c3d4e5f-6a7b-4c8d-8e9f-0a1b2c3d4e5f",
          status: "failed",
          createdAt: "2026-11-23T19:05:00Z",
          fulfillmentStatus: "failed",
        },
        queueStatus: "activation_failed",
      },
    ],
    nextCursor: "next+/=",
    cursor: "current+/=",
    scope: "fixture-scope",
    baseHref: "/orders/queue?status=paid_not_ready&minAgeHours=24",
    filter: { status: "paid_not_ready", minAgeHours: 24, maxAgeHours: null },
  };
}

describe("WorkQueueView", () => {
  it("renders all queue outcomes with read-only detail links preserving filter context", () => {
    render(
      <WorkQueueView
        result={okResult()}
        formValues={{ status: "paid_not_ready", minAgeHours: "24", maxAgeHours: "" }}
      />,
    );

    expect(screen.getByRole("heading", { name: "Order work queue" })).toBeDefined();
    expect(screen.getAllByText("Awaiting approval").length).toBeGreaterThanOrEqual(1);
    expect(screen.getAllByText("Paid, not ready").length).toBeGreaterThanOrEqual(1);
    expect(screen.getAllByText("Activation failed").length).toBeGreaterThanOrEqual(1);
    expect(screen.getAllByText("Failed").length).toBeGreaterThanOrEqual(2);
    const currentHref = `${okResult().baseHref}&cursor=${encodeURIComponent("current+/=")}`;
    expect(screen.getByRole("link", { name: TERMINAL }).getAttribute("href")).toBe(
      `/orders/${NORTH}/${TERMINAL}?return=${encodeURIComponent(currentHref)}`,
    );
    expect(screen.getAllByRole("link", { name: "Example North" })[0]?.getAttribute("href")).toBe(
      `/orders/${NORTH}?return=${encodeURIComponent(currentHref)}`,
    );
    expect(screen.queryByRole("button", { name: /approve|reject|record evidence/i })).toBeNull();
    expect(document.querySelector('input[name="cursor"]')).toBeNull();
    const form = document.querySelector("form");
    expect(form?.getAttribute("action")).toBe("/orders/queue");
    expect(form?.getAttribute("method")).toBe("get");
    expect(screen.getByLabelText("Minimum age (hours)")).toBeDefined();
    expect(screen.getByLabelText("Maximum age (hours)")).toBeDefined();
    expect(screen.getByRole("link", { name: "Next" }).getAttribute("href")).toContain(
      "cursor=next%2B%2F%3D",
    );
  });

  it("shows empty and invalid filter states without inventing rows", () => {
    render(
      <WorkQueueView
        result={{ ...okResult(), items: [], cursor: null, nextCursor: null }}
        formValues={{ status: "", minAgeHours: "", maxAgeHours: "" }}
      />,
    );
    expect(screen.getByText("No orders match these queue filters.")).toBeDefined();
    expect(screen.queryByRole("table")).toBeNull();
    cleanup();

    render(
      <WorkQueueView
        result={{ kind: "invalid", message: "invalidQueueFilter" }}
        formValues={{ status: "active", minAgeHours: "25", maxAgeHours: "24" }}
      />,
    );
    expect(screen.getByText(/Choose valid queue filters/i)).toBeDefined();
    expect(screen.queryByRole("table")).toBeNull();
  });

  it("resets continuation context through the first filtered page link", () => {
    render(
      <WorkQueueView
        result={{
          kind: "cursorRejected",
          message: "cursorExpired",
          firstPageHref: "/orders/queue?status=awaiting_approval",
        }}
        formValues={{ status: "awaiting_approval", minAgeHours: "", maxAgeHours: "" }}
      />,
    );

    expect(screen.getByText(/no longer valid/i)).toBeDefined();
    expect(screen.getByRole("link", { name: "First page" }).getAttribute("href")).toBe(
      "/orders/queue?status=awaiting_approval",
    );
  });
});
