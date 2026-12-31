import { afterEach, describe, expect, it } from "bun:test";
import { cleanup, screen } from "@testing-library/react";
import { render } from "@/testing/render";
import { WorkspaceView } from "./workspace-view";

afterEach(cleanup);

const TENANT = "a1b2c3d4-e5f6-4a7b-8c9d-0e1f2a3b4c5d";
const ORDER_ONE = "c3d4e5f6-a7b8-4c9d-8e0f-2a3b4c5d6e7f";
const ORDER_TWO = "0a1b2c3d-4e5f-4a6b-8c7d-8e9f0a1b2c3d";
const QUEUE_RETURN = "/orders/queue?status=paid_not_ready&minAgeHours=24";

describe("WorkspaceView", () => {
  it("renders recent order summaries with nullable values and detail links", () => {
    render(
      <WorkspaceView
        tenantId={TENANT}
        returnHref={QUEUE_RETURN}
        result={{
          kind: "ok",
          organization: { tenantId: TENANT, displayName: "Example North" },
          recentOrders: [
            {
              orderId: ORDER_ONE,
              subscriptionId: null,
              status: "pendingReadiness",
              createdAt: "2026-11-23T19:15:00Z",
              fulfillmentStatus: null,
            },
            {
              orderId: ORDER_TWO,
              subscriptionId: "d4e5f6a7-b8c9-4d0e-9f1a-3b4c5d6e7f80",
              status: "failed",
              createdAt: "2026-11-23T19:05:00Z",
              fulfillmentStatus: "failed",
            },
          ],
        }}
      />,
    );

    expect(screen.getByRole("heading", { name: "Example North" })).toBeDefined();
    expect(screen.getByText(TENANT)).toBeDefined();
    expect(screen.getAllByText("Failed").length).toBeGreaterThanOrEqual(2);
    expect(screen.getAllByText("Not recorded").length).toBeGreaterThanOrEqual(2);
    const workspaceHref = `/orders/${TENANT}?return=${encodeURIComponent(QUEUE_RETURN)}`;
    expect(screen.getByRole("link", { name: ORDER_ONE }).getAttribute("href")).toBe(
      `/orders/${TENANT}/${ORDER_ONE}?return=${encodeURIComponent(workspaceHref)}`,
    );
    expect(screen.getByRole("link", { name: ORDER_TWO }).getAttribute("href")).toBe(
      `/orders/${TENANT}/${ORDER_TWO}?return=${encodeURIComponent(workspaceHref)}`,
    );
    expect(screen.getByRole("link", { name: "Back to work queue" }).getAttribute("href")).toBe(
      QUEUE_RETURN,
    );
    expect(screen.queryByRole("button", { name: /approve|reject/i })).toBeNull();
  });

  it("shows an empty workspace without inventing rows", () => {
    render(
      <WorkspaceView
        tenantId={TENANT}
        result={{
          kind: "ok",
          organization: { tenantId: TENANT, displayName: "Example South" },
          recentOrders: [],
        }}
      />,
    );

    expect(screen.getByText("No orders are recorded for this organization yet.")).toBeDefined();
    expect(screen.queryByRole("table")).toBeNull();
    expect(screen.getByRole("link", { name: "Back to lookup" }).getAttribute("href")).toBe(
      "/orders",
    );
  });

  it("shows denied and invalid workspace states", () => {
    render(<WorkspaceView tenantId={TENANT} result={{ kind: "forbidden" }} />);
    expect(screen.getByText(/not available/i)).toBeDefined();
    cleanup();

    render(
      <WorkspaceView
        tenantId="not-a-uuid"
        result={{ kind: "invalid", message: "invalidTenant" }}
      />,
    );
    expect(screen.getByText(/exactly as issued by Keycloak/i)).toBeDefined();
  });
});
