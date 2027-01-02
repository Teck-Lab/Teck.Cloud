import { afterEach, describe, expect, it } from "bun:test";
import { cleanup, fireEvent, screen, waitFor, within } from "@testing-library/react";
import {
  EVIDENCE_REFERENCE,
  makeAdminOrder,
  makePendingApprovalOrder,
  makeRejectedOrder,
  ORDER_ID,
  PLACEMENT_ID,
  TENANT_ID,
} from "@/server/commerce/fixtures.testing";
import type { OrderDetailResult } from "@/server/commerce/orders";
import type { OrderLoadResult } from "@/server/commerce/types";
import type { AdminOrderView } from "@/server/commerce/validate";
import { render } from "@/testing/render";
import type { MutationAction, MutationState } from "./action-state";
import { MutationNotice } from "./mutation-notice";
import {
  type DetailActions,
  OrderDetailView,
  orderMutationAvailability,
} from "./order-detail-view";

afterEach(cleanup);

const idle: MutationAction = async () => ({ status: "idle" });
const actions: DetailActions = { decide: idle, recordEvidence: idle };

function okResult(order = makeAdminOrder()): OrderLoadResult {
  return { kind: "ok", tenantId: TENANT_ID, orderId: ORDER_ID, order };
}

function viewResult(order: AdminOrderView): OrderDetailResult {
  return { kind: "ok", tenantId: TENANT_ID, orderId: ORDER_ID, order };
}

describe("OrderDetailView", () => {
  it("shows payment, decision, readiness and audit facts", () => {
    const order = makeAdminOrder({
      fulfillment: {
        status: "verifying",
        placementId: PLACEMENT_ID,
        evidenceReference: EVIDENCE_REFERENCE,
        observedAt: null,
        failureCode: "probe_unavailable",
      },
    });
    render(<OrderDetailView result={okResult(order)} actions={actions} />);

    expect(screen.getByRole("heading", { name: "Payment" })).toBeDefined();
    expect(screen.getByRole("heading", { name: "Decision" })).toBeDefined();
    expect(screen.getByRole("heading", { name: "Readiness" })).toBeDefined();
    expect(screen.getByRole("heading", { name: "Audit" })).toBeDefined();
    expect(screen.getAllByText("Paid").length).toBeGreaterThan(0);
    expect(screen.getByText("Probe unavailable; retrying")).toBeDefined();
    expect(screen.getAllByText(EVIDENCE_REFERENCE).length).toBeGreaterThan(0);
    expect(screen.getAllByText(/Verified purchase order and tenant intent/).length).toBeGreaterThan(
      0,
    );
  });

  it("offers a reason-required final decision only while approval is pending", () => {
    render(<OrderDetailView result={okResult(makePendingApprovalOrder())} actions={actions} />);

    const reason = screen.getByLabelText("Decision reason") as HTMLTextAreaElement;
    expect(reason.required).toBe(true);
    expect(reason.maxLength).toBe(512);
    expect(screen.getByRole("button", { name: "Approve" })).toBeDefined();
    expect(screen.getByRole("button", { name: "Reject" })).toBeDefined();
    expect(screen.queryByLabelText("Placement UUID")).toBeNull();
  });

  it("shows UUID and manual evidence fields for an approved paid order awaiting readiness", () => {
    render(<OrderDetailView result={okResult(makeAdminOrder())} actions={actions} />);

    const placement = screen.getByLabelText("Placement UUID") as HTMLInputElement;
    expect(placement.pattern).toBe("[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}");
    expect(placement.required).toBe(true);
    expect(screen.getByLabelText("Manual evidence reference")).toBeDefined();
    expect(screen.getByRole("button", { name: "Record evidence" })).toBeDefined();
    expect(screen.queryByLabelText("Decision reason")).toBeNull();
    expect(screen.getByText(/never marks the order/)).toBeDefined();
  });

  it("does not offer decision or evidence controls after a final rejection", () => {
    render(<OrderDetailView result={okResult(makeRejectedOrder())} actions={actions} />);

    expect(screen.queryByRole("button", { name: "Approve" })).toBeNull();
    expect(screen.queryByRole("button", { name: "Reject" })).toBeNull();
    expect(screen.queryByLabelText("Placement UUID")).toBeNull();
    expect(screen.getByText(/A final staff decision is recorded/)).toBeDefined();
    expect(
      screen.getAllByText("Purchase order did not match the requesting organization.").length,
    ).toBeGreaterThan(0);
  });

  it("offers manual placement evidence recovery after a failed placement", () => {
    const order = makeAdminOrder({
      status: "failed",
      revision: 5,
      fulfillment: {
        status: "failed",
        placementId: PLACEMENT_ID,
        evidenceReference: EVIDENCE_REFERENCE,
        observedAt: "2026-11-23T20:20:00Z",
        failureCode: "binding_mismatch",
      },
    });
    render(<OrderDetailView result={okResult(order)} actions={actions} />);

    expect(screen.getByLabelText("Placement UUID")).toBeDefined();
    expect(screen.getByLabelText("Manual evidence reference")).toBeDefined();
    expect(screen.getByRole("button", { name: "Record evidence" })).toBeDefined();
    expect(screen.queryByRole("button", { name: "Approve" })).toBeNull();
    expect(screen.queryByRole("button", { name: "Reject" })).toBeNull();
  });

  it("keeps a decision conflict notice after the order is finalized", async () => {
    const conflictAction: MutationAction = async () => ({
      status: "conflict",
      message: "concurrentChange",
      current: {
        revision: 5,
        status: "pendingReadiness",
        approvalStatus: "approved",
      },
    });
    const conflictActions: DetailActions = { decide: conflictAction, recordEvidence: idle };
    const { rerender } = render(
      <OrderDetailView result={okResult(makePendingApprovalOrder())} actions={conflictActions} />,
    );

    fireEvent.change(screen.getByLabelText("Decision reason"), {
      target: { value: "Representative verified the purchase order and tenant intent." },
    });
    fireEvent.click(screen.getByRole("button", { name: "Approve" }));
    await waitFor(() =>
      expect(
        screen.getByText(
          "This order changed while you were reviewing it. The current state has been read again; review it before trying again.",
        ),
      ).toBeDefined(),
    );
    expect(screen.getByText(/Current revision 5/)).toBeDefined();

    rerender(
      <OrderDetailView
        result={okResult(makeAdminOrder({ revision: 5 }))}
        actions={conflictActions}
      />,
    );

    expect(
      screen.getByText(
        "This order changed while you were reviewing it. The current state has been read again; review it before trying again.",
      ),
    ).toBeDefined();
    expect(screen.getByText(/Current revision 5/)).toBeDefined();
    expect(screen.getByText(/A final staff decision is recorded/)).toBeDefined();
    expect(screen.queryByRole("button", { name: "Approve" })).toBeNull();
    expect(screen.queryByRole("button", { name: "Reject" })).toBeNull();
  });

  it("does not force payment or readiness when an order is already active", () => {
    const active = makeAdminOrder({
      status: "active",
      fulfillment: {
        status: "ready",
        placementId: PLACEMENT_ID,
        evidenceReference: EVIDENCE_REFERENCE,
        observedAt: "2026-11-23T20:15:00Z",
        failureCode: null,
      },
    });
    render(<OrderDetailView result={okResult(active)} actions={actions} />);

    expect(screen.queryByRole("button", { name: /force|mark|provision|delete/i })).toBeNull();
    expect(screen.queryByLabelText("Decision reason")).toBeNull();
    expect(screen.queryByLabelText("Placement UUID")).not.toBeNull();
    expect(screen.getByText(/A final staff decision is recorded/)).toBeDefined();
  });

  it("renders an unknown additive order status neutrally without mutation controls", () => {
    const order: AdminOrderView = { ...makeAdminOrder(), status: "pendingReview" };
    render(<OrderDetailView result={viewResult(order)} actions={actions} />);

    expect(screen.getByText("Unknown")).toBeDefined();
    expect(screen.getByText(/does not recognise/)).toBeDefined();
    expect(screen.queryByRole("button", { name: "Approve" })).toBeNull();
    expect(screen.queryByRole("button", { name: "Reject" })).toBeNull();
    expect(screen.queryByLabelText("Placement UUID")).toBeNull();
    expect(screen.queryByText(/A final staff decision is recorded/)).toBeNull();
    expect(screen.queryByText(/becomes available after payment/)).toBeNull();
  });

  it("fails closed when a nested status is additive", () => {
    const base = makeAdminOrder({ status: "pendingApproval" });
    const order: AdminOrderView = {
      ...base,
      approval: { ...base.approval, status: "escalated" },
    };

    expect(orderMutationAvailability(order)).toEqual({
      knownOrderStatus: true,
      knownApprovalStatus: false,
      canDecide: false,
      canRecordEvidence: false,
    });

    render(<OrderDetailView result={viewResult(order)} actions={actions} />);

    expect(screen.getByText(/does not recognise/)).toBeDefined();
    expect(screen.queryByRole("button", { name: "Approve" })).toBeNull();
    expect(screen.queryByLabelText("Placement UUID")).toBeNull();
    expect(screen.queryByText(/A final staff decision is recorded/)).toBeNull();
  });

  it("renders expired, denied, missing and unavailable states without staff secrets", () => {
    render(<OrderDetailView result={{ kind: "unauthorized" }} actions={actions} />);
    expect(screen.getByText(/session has expired/i)).toBeDefined();
    expect(screen.getByRole("link", { name: "Sign in" }).getAttribute("href")).toBe("/sign-in");
    cleanup();

    render(<OrderDetailView result={{ kind: "forbidden" }} actions={actions} />);
    expect(screen.getByText(/do not have permission/i)).toBeDefined();
    cleanup();

    render(<OrderDetailView result={{ kind: "notFound" }} actions={actions} />);
    expect(screen.getByText(/not available for the selected tenant/i)).toBeDefined();
    cleanup();

    render(<OrderDetailView result={{ kind: "unavailable" }} actions={actions} />);
    expect(screen.getByText(/temporarily unavailable/i)).toBeDefined();

    const text = document.body.textContent ?? "";
    expect(text).not.toContain("license");
    expect(text).not.toContain("provider");
    expect(text).not.toContain("fixture-token");
    expect(text).not.toMatch(/force[- ]?(paid|ready)/i);
  });

  it("preserves validated return context when detail loading fails", () => {
    const queueReturn = "/orders/queue?status=paid_not_ready&minAgeHours=24";
    render(
      <OrderDetailView
        result={{ kind: "unavailable" }}
        actions={actions}
        returnHref={queueReturn}
      />,
    );
    expect(screen.getByRole("link", { name: "Back to work queue" }).getAttribute("href")).toBe(
      queueReturn,
    );
    cleanup();

    const lookupReturn = `/orders?orderId=${ORDER_ID}`;
    render(
      <OrderDetailView
        result={{ kind: "forbidden" }}
        actions={actions}
        returnHref={lookupReturn}
      />,
    );
    expect(screen.getByRole("link", { name: "Back to lookup" }).getAttribute("href")).toBe(
      lookupReturn,
    );
    cleanup();

    const workspaceReturn = `/orders/${TENANT_ID}?return=${encodeURIComponent(lookupReturn)}`;
    render(
      <OrderDetailView
        result={{ kind: "notFound" }}
        actions={actions}
        returnHref={workspaceReturn}
      />,
    );
    expect(screen.getByRole("link", { name: "Back to workspace" }).getAttribute("href")).toBe(
      workspaceReturn,
    );
  });

  it("uses the same return context labels and destinations on a successful detail", () => {
    const queueReturn = "/orders/queue?status=paid_not_ready&minAgeHours=24";
    render(<OrderDetailView result={okResult()} actions={actions} returnHref={queueReturn} />);
    expect(screen.getByRole("link", { name: "Back to work queue" }).getAttribute("href")).toBe(
      queueReturn,
    );
    cleanup();

    const lookupReturn = `/orders?orderId=${ORDER_ID}`;
    render(<OrderDetailView result={okResult()} actions={actions} returnHref={lookupReturn} />);
    expect(screen.getByRole("link", { name: "Back to lookup" }).getAttribute("href")).toBe(
      lookupReturn,
    );
    expect(screen.queryByRole("link", { name: "Back to tenant orders" })).toBeNull();
    cleanup();

    const searchReturn = "/orders?name=Example&cursor=opaque";
    render(<OrderDetailView result={okResult()} actions={actions} returnHref={searchReturn} />);
    expect(screen.getByRole("link", { name: "Back to lookup" }).getAttribute("href")).toBe(
      searchReturn,
    );
    cleanup();

    const workspaceReturn = `/orders/${TENANT_ID}?return=${encodeURIComponent(lookupReturn)}`;
    render(<OrderDetailView result={okResult()} actions={actions} returnHref={workspaceReturn} />);
    expect(screen.getByRole("link", { name: "Back to workspace" }).getAttribute("href")).toBe(
      workspaceReturn,
    );
    cleanup();

    render(<OrderDetailView result={okResult()} actions={actions} />);
    expect(screen.getByRole("link", { name: "Back to tenant orders" }).getAttribute("href")).toBe(
      `/orders?tenantId=${TENANT_ID}`,
    );
  });

  it("never renders a license envelope or provider reference in a successful detail", () => {
    render(<OrderDetailView result={okResult()} actions={actions} />);

    const text = document.body.textContent ?? "";
    expect(text).not.toContain("license");
    expect(text).not.toContain("provider");
    expect(text).not.toContain("checkout");
  });

  it("reports a conflict with the freshly read revision and no success claim", () => {
    const state: MutationState = {
      status: "conflict",
      message: "concurrentChange",
      current: {
        revision: 6,
        status: "pendingReadiness",
        approvalStatus: "approved",
      },
    };
    render(<MutationNotice state={state} />);

    expect(screen.getByText(/Current revision 6/)).toBeDefined();
    expect(screen.queryByText(/Decision recorded/)).toBeNull();
  });

  it("reports a recorded decision once", () => {
    const state: MutationState = {
      status: "success",
      message: "decisionSaved",
    };
    render(<MutationNotice state={state} />);

    expect(screen.getByText("Decision recorded.")).toBeDefined();
  });

  it("shows the saved product family and original offer in the purchase summary", () => {
    render(
      <OrderDetailView
        result={okResult(
          makeAdminOrder({
            productFamilyId: "postgresql",
            offerId: "postgres-dedicated-monthly",
          }),
        )}
        actions={actions}
      />,
    );

    const purchase = screen.getByRole("heading", { name: "Purchase" }).closest("article");
    if (purchase === null) throw new Error("expected purchase summary");
    expect(within(purchase).getByText("Product family")).toBeDefined();
    expect(within(purchase).getByText("PostgreSQL")).toBeDefined();
    expect(within(purchase).getByText("Original offer")).toBeDefined();
    expect(within(purchase).getByText("postgres-dedicated-monthly")).toBeDefined();
    expect(within(purchase).getByText("Dedicated")).toBeDefined();
    expect(within(purchase).getByText("$35.00")).toBeDefined();
    expect(within(purchase).queryByRole("button")).toBeNull();
    expect(within(purchase).queryByRole("link")).toBeNull();
  });

  it("shows an opaque future family and localized unknown history without a catalog lookup", () => {
    render(
      <OrderDetailView
        result={okResult(
          makeAdminOrder({
            productFamilyId: "future-db",
            offerId: "opaque/offer-v2",
          }),
        )}
        actions={actions}
      />,
    );

    const purchase = screen.getByRole("heading", { name: "Purchase" }).closest("article");
    if (purchase === null) throw new Error("expected purchase summary");
    expect(within(purchase).getByText("future-db")).toBeDefined();
    expect(within(purchase).getByText("opaque/offer-v2")).toBeDefined();
    cleanup();

    render(
      <OrderDetailView
        result={okResult(
          makeAdminOrder({
            productFamilyId: undefined,
            offerId: undefined,
          }),
        )}
        actions={actions}
      />,
      { locale: "da" },
    );

    const legacy = screen.getByRole("heading", { name: "Køb" }).closest("article");
    if (legacy === null) throw new Error("expected purchase summary");
    expect(within(legacy).getByText("Familie ikke registreret")).toBeDefined();
    expect(within(legacy).getByText("Ikke registreret")).toBeDefined();
  });
});
