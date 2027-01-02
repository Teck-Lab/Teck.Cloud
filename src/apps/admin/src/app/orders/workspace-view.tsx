import { Notice } from "@teck/ui/blocks/notice";
import { StatusBadge } from "@teck/ui/blocks/status-badge";
import { useLocale, useTranslations } from "next-intl";
import type { ReactNode } from "react";
import { formatTimestamp, MESSAGES, type WorkspaceResult } from "@/server/commerce/types";

type WorkspaceViewProps = {
  result: WorkspaceResult;
  tenantId: string;
  returnHref?: string | null;
};

const FULFILLMENT_LABELS: Record<string, string> = {
  awaitingEvidence: "awaitEvidence",
  verifying: "verifying",
  ready: "ready",
  failed: "failed",
};

function StateNotice({ children }: { children: ReactNode }) {
  return <Notice tone="error">{children}</Notice>;
}

function FulfillmentLabel({ value }: { value: string | null }) {
  const t = useTranslations();
  if (value === null) return <span>{t("notRecorded")}</span>;
  return (
    <span>
      {Object.hasOwn(FULFILLMENT_LABELS, value)
        ? t(FULFILLMENT_LABELS[value] as string)
        : t("unknown")}
    </span>
  );
}

export function WorkspaceView({ result, tenantId, returnHref = null }: WorkspaceViewProps) {
  const t = useTranslations();
  const locale = useLocale();
  const backHref = returnHref ?? "/orders";
  const backLabel =
    returnHref?.startsWith("/orders/queue") === true ? t("backToQueue") : t("backToDiscovery");
  const workspaceHref =
    returnHref === null
      ? `/orders/${tenantId}`
      : `/orders/${tenantId}?return=${encodeURIComponent(returnHref)}`;

  return (
    <section className="mx-auto flex w-full max-w-5xl flex-col gap-6 px-6 py-10">
      <div className="flex flex-wrap items-center justify-between gap-2">
        <a className="text-sm text-muted-foreground underline" href={backHref}>
          {backLabel}
        </a>
        <a className="text-sm text-muted-foreground underline" href="/orders/queue">
          {t("openQueue")}
        </a>
      </div>
      <header className="flex flex-col gap-1">
        <p className="text-xs font-medium uppercase tracking-wide text-muted-foreground">
          {t("administration")}
        </p>
        <h1 className="break-words text-2xl font-semibold tracking-tight text-foreground">
          {result.kind === "ok" ? result.organization.displayName : t("workspaceTitle")}
        </h1>
        <p className="break-all font-mono text-xs text-muted-foreground">
          {result.kind === "ok" ? result.organization.tenantId : tenantId}
        </p>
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
      {result.kind === "forbidden" || result.kind === "notFound" ? (
        <StateNotice>{t(MESSAGES.tenantNotFound)}</StateNotice>
      ) : null}
      {result.kind === "unavailable" ? <StateNotice>{t(MESSAGES.unavailable)}</StateNotice> : null}
      {result.kind === "error" ? <StateNotice>{t(result.message)}</StateNotice> : null}

      {result.kind === "ok" ? (
        <section className="flex flex-col gap-3">
          <h2 className="text-base font-medium text-foreground">{t("recentOrders")}</h2>
          {result.recentOrders.length === 0 ? (
            <Notice tone="info">{t("noRecentOrders")}</Notice>
          ) : (
            <div className="overflow-x-auto rounded-lg border border-border">
              <table className="w-full border-collapse text-left text-sm">
                <caption className="sr-only">{t("recentOrders")}</caption>
                <thead>
                  <tr className="border-b border-border bg-muted">
                    <th scope="col" className="px-3 py-2 font-medium">
                      {t("order")}
                    </th>
                    <th scope="col" className="px-3 py-2 font-medium">
                      {t("status")}
                    </th>
                    <th scope="col" className="px-3 py-2 font-medium">
                      {t("fulfillment")}
                    </th>
                    <th scope="col" className="px-3 py-2 font-medium">
                      {t("subscription")}
                    </th>
                    <th scope="col" className="px-3 py-2 font-medium">
                      {t("createdAt")}
                    </th>
                  </tr>
                </thead>
                <tbody>
                  {result.recentOrders.map((order) => (
                    <tr key={order.orderId} className="border-b border-border last:border-b-0">
                      <td className="px-3 py-2">
                        <a
                          className="break-all font-mono text-xs font-medium text-primary underline-offset-4 hover:underline focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-ring"
                          href={`/orders/${result.organization.tenantId}/${order.orderId}?return=${encodeURIComponent(workspaceHref)}`}
                        >
                          {order.orderId}
                        </a>
                      </td>
                      <td className="px-3 py-2">
                        <StatusBadge labels={t.raw("ui.statuses")} status={order.status} />
                      </td>
                      <td className="px-3 py-2">
                        <FulfillmentLabel value={order.fulfillmentStatus} />
                      </td>
                      <td className="break-all px-3 py-2 font-mono text-xs">
                        {order.subscriptionId ?? t("notRecorded")}
                      </td>
                      <td className="whitespace-nowrap px-3 py-2">
                        {formatTimestamp(order.createdAt, locale)}
                      </td>
                    </tr>
                  ))}
                </tbody>
              </table>
            </div>
          )}
        </section>
      ) : null}
    </section>
  );
}
