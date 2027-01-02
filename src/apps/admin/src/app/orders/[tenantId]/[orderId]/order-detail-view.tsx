import { Notice } from "@teck/ui/blocks/notice";
import { StatusBadge } from "@teck/ui/blocks/status-badge";
import { Badge } from "@teck/ui/components/badge";
import { useLocale, useTranslations } from "next-intl";
import type { ReactNode } from "react";
import type { OrderDetailResult } from "@/server/commerce/orders";
import {
  formatMoney,
  formatProductFamily,
  formatTimestamp,
  MESSAGES,
} from "@/server/commerce/types";
import type { AdminOrderView } from "@/server/commerce/validate";
import type { MutationAction } from "./action-state";
import { DecisionForm, type DecisionNotice } from "./decision-form";
import { EvidenceForm } from "./evidence-form";

export type DetailActions = {
  decide: MutationAction;
  recordEvidence: MutationAction;
};

type OrderDetailViewProps = {
  result: OrderDetailResult;
  actions: DetailActions;
  returnHref?: string | null;
};

const PAYMENT_LABELS: Record<string, string> = {
  pending: "pending",
  paid: "paid",
};

const APPROVAL_LABELS: Record<string, string> = {
  pending: "pending",
  approved: "approved",
  rejected: "rejected",
};

const FULFILLMENT_LABELS: Record<string, string> = {
  awaitingEvidence: "awaitEvidence",
  verifying: "verifying",
  ready: "ready",
  failed: "failed",
};

const FAILURE_LABELS: Record<string, string> = {
  binding_mismatch: "bindingMismatch",
  capability_unavailable: "missingCapability",
  probe_unavailable: "retryProbe",
};

const AUDIT_LABELS: Record<string, string> = {
  approve: "approved",
  reject: "rejected",
  recordPlacementEvidence: "evidenceAdded",
};

const KNOWN_ORDER_STATUSES: Readonly<Record<string, true>> = {
  pendingPayment: true,
  pendingApproval: true,
  pendingReadiness: true,
  active: true,
  rejected: true,
  failed: true,
};

const KNOWN_APPROVAL_STATUSES: Readonly<Record<string, true>> = {
  pending: true,
  approved: true,
  rejected: true,
};

const FINAL_APPROVAL_STATUSES: Readonly<Record<string, true>> = {
  approved: true,
  rejected: true,
};

const EVIDENCE_ELIGIBLE_STATUSES: Readonly<Record<string, true>> = {
  pendingReadiness: true,
  active: true,
  failed: true,
};

export type OrderMutationAvailability = {
  knownOrderStatus: boolean;
  knownApprovalStatus: boolean;
  canDecide: boolean;
  canRecordEvidence: boolean;
};

/**
 * Commerce v1 is additive, so an unknown status renders neutrally and never
 * unlocks a mutation. Controls opt in only for states this console knows.
 */
export function orderMutationAvailability(
  order: Pick<AdminOrderView, "status" | "payment" | "approval">,
): OrderMutationAvailability {
  const knownOrderStatus = KNOWN_ORDER_STATUSES[order.status] === true;
  const knownApprovalStatus = KNOWN_APPROVAL_STATUSES[order.approval.status] === true;
  const canDecide =
    knownOrderStatus && order.status === "pendingApproval" && order.approval.status === "pending";
  const canRecordEvidence =
    knownOrderStatus &&
    knownApprovalStatus &&
    EVIDENCE_ELIGIBLE_STATUSES[order.status] === true &&
    order.approval.status === "approved" &&
    order.payment.status === "paid";
  return { knownOrderStatus, knownApprovalStatus, canDecide, canRecordEvidence };
}

function StateNotice({ children }: { children: ReactNode }) {
  return <Notice tone="error">{children}</Notice>;
}

/** Own-property lookup so an additive status can never resolve a prototype key. */
function labelFor(
  t: (key: string) => string,
  labels: Readonly<Record<string, string>>,
  key: string,
): string | undefined {
  return Object.hasOwn(labels, key) ? t(labels[key] as string) : undefined;
}

const WORKSPACE_RETURN_PATTERN =
  /^\/orders\/[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}(?:[?/]|$)/u;

type ReturnContext = {
  href: string;
  labelKey: "backToQueue" | "backToWorkspace" | "backToDiscovery";
};

function returnContext(returnHref: string | null): ReturnContext | null {
  if (returnHref === null) return null;
  if (returnHref.startsWith("/orders/queue")) {
    return { href: returnHref, labelKey: "backToQueue" };
  }
  if (WORKSPACE_RETURN_PATTERN.test(returnHref)) {
    return { href: returnHref, labelKey: "backToWorkspace" };
  }
  return { href: returnHref, labelKey: "backToDiscovery" };
}

function Fact({ label, children }: { label: string; children: ReactNode }) {
  return (
    <div className="min-w-0">
      <dt className="text-xs uppercase tracking-wide text-muted-foreground">{label}</dt>
      <dd className="mt-1 break-words text-sm text-foreground">{children}</dd>
    </div>
  );
}

export function OrderDetailView({ result, actions, returnHref = null }: OrderDetailViewProps) {
  const locale = useLocale();
  const t = useTranslations();
  const returnBack = returnContext(returnHref);

  if (result.kind !== "ok") {
    const failureBackHref = returnBack?.href ?? "/orders";
    const failureBackLabel = returnBack === null ? t("backToOrders") : t(returnBack.labelKey);
    return (
      <section className="mx-auto flex w-full max-w-5xl flex-col gap-6 px-6 py-10">
        <header className="flex flex-col gap-1">
          <p className="text-xs font-medium uppercase tracking-wide text-muted-foreground">
            {t("administration")}
          </p>
          <h1 className="text-2xl font-semibold tracking-tight text-foreground">{t("order")}</h1>
        </header>
        {result.kind === "invalid" ? <StateNotice>{t(result.message)}</StateNotice> : null}
        {result.kind === "unauthorized" ? (
          <div className="flex flex-col gap-3">
            <StateNotice>{t(MESSAGES.unauthorized)}</StateNotice>
            <a className="text-sm underline" href="/sign-in">
              {t("signIn")}
            </a>
          </div>
        ) : null}
        {result.kind === "forbidden" ? <StateNotice>{t(MESSAGES.forbidden)}</StateNotice> : null}
        {result.kind === "notFound" ? <StateNotice>{t(MESSAGES.notFound)}</StateNotice> : null}
        {result.kind === "unavailable" ? (
          <StateNotice>{t(MESSAGES.unavailable)}</StateNotice>
        ) : null}
        {result.kind === "error" ? <StateNotice>{t(result.message)}</StateNotice> : null}
        <a className="text-sm underline" href={failureBackHref}>
          {failureBackLabel}
        </a>
      </section>
    );
  }

  const { order, tenantId, orderId } = result;
  const { knownOrderStatus, knownApprovalStatus, canDecide, canRecordEvidence } =
    orderMutationAvailability(order);
  const paymentStatusLabel = labelFor(t, PAYMENT_LABELS, order.payment.status) ?? t("unknown");
  const approvalStatusLabel = labelFor(t, APPROVAL_LABELS, order.approval.status) ?? t("unknown");
  const fulfillmentStatusLabel =
    labelFor(t, FULFILLMENT_LABELS, order.fulfillment.status) ?? t("unknown");
  const failureLabel =
    order.fulfillment.failureCode === null
      ? t("noneRecorded")
      : (labelFor(t, FAILURE_LABELS, order.fulfillment.failureCode) ??
        order.fulfillment.failureCode);
  const decisionNotice: DecisionNotice =
    !knownOrderStatus || !knownApprovalStatus
      ? "unknown"
      : FINAL_APPROVAL_STATUSES[order.approval.status] === true
        ? "final"
        : order.status === "pendingPayment"
          ? "pendingPayment"
          : null;
  const tenantHref = `/orders?tenantId=${encodeURIComponent(tenantId)}`;
  const backHref = returnBack?.href ?? tenantHref;
  const backLabel = returnBack === null ? t("tenantOrders") : t(returnBack.labelKey);

  return (
    <section className="mx-auto flex w-full max-w-5xl flex-col gap-6 px-6 py-10">
      <div className="flex flex-wrap items-center justify-between gap-2">
        <a className="text-sm text-muted-foreground underline" href={backHref}>
          {backLabel}
        </a>
        <a className="text-sm text-muted-foreground underline" href="/orders">
          {t("changeTenant")}
        </a>
      </div>

      <header className="flex flex-col gap-3">
        <p className="text-xs font-medium uppercase tracking-wide text-muted-foreground">
          {t("administration")}
        </p>
        <h1 className="break-all font-mono text-xl font-semibold tracking-tight text-foreground">
          {orderId}
        </h1>
        <div className="flex flex-wrap items-center gap-2">
          <StatusBadge labels={t.raw("ui.statuses")} status={order.status} />
          <Badge>{order.tier === "dedicated" ? t("dedicated") : t("shared")}</Badge>
          <span className="text-sm font-medium text-foreground">
            {formatMoney(order.total, locale)}
          </span>
        </div>
        <p className="text-xs text-muted-foreground">
          {t("revision")} {order.revision} {t("lastUpdated")}{" "}
          {formatTimestamp(order.updatedAt, locale)} {t("firstCreated")}{" "}
          {formatTimestamp(order.createdAt, locale)}
        </p>
      </header>

      <article className="rounded-lg border border-border bg-card p-4">
        <h2 className="text-sm font-medium text-foreground">{t("purchase")}</h2>
        <dl className="mt-3 grid gap-3 sm:grid-cols-2 lg:grid-cols-4">
          <Fact label={t("productFamily")}>
            {formatProductFamily(order.productFamilyId, t("familyUnavailable"))}
          </Fact>
          <Fact label={t("originalOffer")}>
            {order.offerId === undefined ? (
              t("notRecorded")
            ) : (
              <span className="break-all font-mono text-xs">{order.offerId}</span>
            )}
          </Fact>
          <Fact label={t("tier")}>{order.tier === "dedicated" ? t("dedicated") : t("shared")}</Fact>
          <Fact label={t("total")}>{formatMoney(order.total, locale)}</Fact>
        </dl>
      </article>

      <div className="grid gap-4 lg:grid-cols-3">
        <article className="rounded-lg border border-border bg-card p-4">
          <h2 className="text-sm font-medium text-foreground">{t("payment")}</h2>
          <dl className="mt-3 flex flex-col gap-3">
            <Fact label={t("status")}>{paymentStatusLabel}</Fact>
            <Fact label={t("paidThrough")}>
              {order.payment.paidThrough === null
                ? t("notRecorded")
                : formatTimestamp(order.payment.paidThrough, locale)}
            </Fact>
          </dl>
        </article>

        <article className="rounded-lg border border-border bg-card p-4">
          <h2 className="text-sm font-medium text-foreground">{t("decision")}</h2>
          <dl className="mt-3 flex flex-col gap-3">
            <Fact label={t("status")}>{approvalStatusLabel}</Fact>
            <Fact label={t("staffActor")}>{order.approval.actorId ?? t("notRecorded")}</Fact>
            <Fact label={t("reason")}>{order.approval.reason ?? t("notRecorded")}</Fact>
            <Fact label={t("recorded")}>
              {order.approval.occurredAt === null
                ? t("notRecorded")
                : formatTimestamp(order.approval.occurredAt, locale)}
            </Fact>
          </dl>
        </article>

        <article className="rounded-lg border border-border bg-card p-4">
          <h2 className="text-sm font-medium text-foreground">{t("readiness")}</h2>
          <dl className="mt-3 flex flex-col gap-3">
            <Fact label={t("status")}>{fulfillmentStatusLabel}</Fact>
            <Fact label={t("failure")}>{failureLabel}</Fact>
            <Fact label={t("placement")}>
              <span className="font-mono text-xs">
                {order.fulfillment.placementId ?? t("notRecorded")}
              </span>
            </Fact>
            <Fact label={t("reference")}>
              <span className="break-all font-mono text-xs">
                {order.fulfillment.evidenceReference ?? t("notRecorded")}
              </span>
            </Fact>
            <Fact label={t("observed")}>
              {order.fulfillment.observedAt === null
                ? t("notRecorded")
                : formatTimestamp(order.fulfillment.observedAt, locale)}
            </Fact>
          </dl>
        </article>
      </div>

      <DecisionForm
        tenantId={tenantId}
        orderId={orderId}
        revision={order.revision}
        action={actions.decide}
        canDecide={canDecide}
        notice={decisionNotice}
      />

      {canRecordEvidence ? (
        <article className="flex flex-col gap-3 rounded-lg border border-border bg-card p-4">
          <h2 className="text-sm font-medium text-foreground">{t("manualEvidence")}</h2>
          <p className="text-xs text-muted-foreground">
            {t("evidenceHelp")} {order.revision}.
          </p>
          <EvidenceForm
            tenantId={tenantId}
            orderId={orderId}
            revision={order.revision}
            action={actions.recordEvidence}
          />
        </article>
      ) : null}

      <article className="rounded-lg border border-border bg-card p-4">
        <h2 className="text-sm font-medium text-foreground">{t("audit")}</h2>
        {order.audit.length === 0 ? (
          <p className="mt-2 text-sm text-muted-foreground">{t("noAudit")}</p>
        ) : (
          <ol className="mt-3 flex flex-col divide-y divide-border">
            {order.audit.map((entry) => (
              <li
                key={`${entry.occurredAt}-${entry.action}-${entry.actorId}`}
                className="flex flex-col gap-1 py-3 first:pt-0 last:pb-0"
              >
                <div className="flex flex-wrap items-center justify-between gap-2">
                  <span className="text-sm font-medium text-foreground">
                    {labelFor(t, AUDIT_LABELS, entry.action) ?? entry.action}
                  </span>
                  <time className="text-xs text-muted-foreground" dateTime={entry.occurredAt}>
                    {formatTimestamp(entry.occurredAt, locale)}
                  </time>
                </div>
                <p className="text-xs text-muted-foreground">
                  {t("actor")} {entry.actorId}
                </p>
                {entry.reason === null ? null : (
                  <p className="break-words text-sm text-foreground">{entry.reason}</p>
                )}
              </li>
            ))}
          </ol>
        )}
      </article>
    </section>
  );
}
