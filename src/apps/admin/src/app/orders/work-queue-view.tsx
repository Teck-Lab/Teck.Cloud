import { Notice } from "@teck/ui/blocks/notice";
import { Pagination } from "@teck/ui/blocks/pagination";
import { StatusBadge } from "@teck/ui/blocks/status-badge";
import { Button } from "@teck/ui/components/button";
import { Field } from "@teck/ui/components/field";
import { Input } from "@teck/ui/components/input";
import { Select } from "@teck/ui/components/select";
import { useLocale, useTranslations } from "next-intl";
import type { ReactNode } from "react";
import { formatTimestamp, MESSAGES, type WorkQueueResult } from "@/server/commerce/types";

type WorkQueueViewProps = {
  result: WorkQueueResult;
  formValues: { status: string; minAgeHours: string; maxAgeHours: string };
};

const QUEUE_STATUS_LABELS: Record<string, string> = {
  awaiting_approval: "awaitingApproval",
  paid_not_ready: "paidNotReady",
  activation_failed: "activationFailed",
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

export function WorkQueueView({ result, formValues }: WorkQueueViewProps) {
  const t = useTranslations();
  const locale = useLocale();
  const statusValue =
    result.kind === "ok" && result.filter.status !== null
      ? result.filter.status
      : formValues.status;
  const minValue =
    result.kind === "ok" && result.filter.minAgeHours !== null
      ? String(result.filter.minAgeHours)
      : formValues.minAgeHours;
  const maxValue =
    result.kind === "ok" && result.filter.maxAgeHours !== null
      ? String(result.filter.maxAgeHours)
      : formValues.maxAgeHours;
  const queueHref =
    result.kind === "ok" && result.cursor !== null
      ? `${result.baseHref}${result.baseHref.includes("?") ? "&" : "?"}cursor=${encodeURIComponent(result.cursor)}`
      : result.kind === "ok"
        ? result.baseHref
        : "/orders/queue";

  return (
    <section className="mx-auto flex w-full max-w-6xl flex-col gap-6 px-6 py-10">
      <header className="flex flex-col gap-1">
        <p className="text-xs font-medium uppercase tracking-wide text-muted-foreground">
          {t("administration")}
        </p>
        <h1 className="text-2xl font-semibold tracking-tight text-foreground">{t("queueTitle")}</h1>
        <p className="max-w-3xl text-sm text-muted-foreground">{t("queueHelp")}</p>
        <div>
          <a className="text-sm text-muted-foreground underline" href="/orders">
            {t("backToDiscovery")}
          </a>
        </div>
      </header>

      <form
        action="/orders/queue"
        method="get"
        className="flex flex-col gap-3 rounded-lg border border-border bg-card p-4 sm:flex-row sm:flex-wrap sm:items-end"
      >
        <div className="min-w-44 flex-1">
          <Field label={t("filterStatus")} htmlFor="queue-status">
            <Select
              id="queue-status"
              name="status"
              defaultValue={statusValue}
              options={[
                { value: "", label: t("allQueueStatuses") },
                { value: "awaiting_approval", label: t("awaitingApproval") },
                { value: "paid_not_ready", label: t("paidNotReady") },
                { value: "activation_failed", label: t("activationFailed") },
              ]}
            />
          </Field>
        </div>
        <div className="w-40">
          <Field label={t("minAgeHours")} htmlFor="queue-min-age">
            <Input
              id="queue-min-age"
              name="minAgeHours"
              type="number"
              min={0}
              max={8760}
              step={1}
              inputMode="numeric"
              defaultValue={minValue}
              aria-describedby="queue-age-help"
            />
          </Field>
        </div>
        <div className="w-40">
          <Field label={t("maxAgeHours")} htmlFor="queue-max-age">
            <Input
              id="queue-max-age"
              name="maxAgeHours"
              type="number"
              min={0}
              max={8760}
              step={1}
              inputMode="numeric"
              defaultValue={maxValue}
            />
          </Field>
        </div>
        <div className="flex flex-wrap items-center gap-3">
          <Button type="submit">{t("applyFilters")}</Button>
          <a className="text-sm text-muted-foreground underline" href="/orders/queue">
            {t("resetFilters")}
          </a>
        </div>
        <p id="queue-age-help" className="w-full text-xs text-muted-foreground">
          {t("ageHelp")}
        </p>
      </form>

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
      {result.kind === "unavailable" ? <StateNotice>{t(MESSAGES.unavailable)}</StateNotice> : null}
      {result.kind === "error" ? <StateNotice>{t(result.message)}</StateNotice> : null}
      {result.kind === "cursorRejected" ? (
        <div className="flex flex-col gap-3">
          <StateNotice>{t(result.message)}</StateNotice>
          <a className="text-sm underline" href={result.firstPageHref}>
            {t("firstPage")}
          </a>
        </div>
      ) : null}

      {result.kind === "ok" ? (
        <div className="flex flex-col gap-4">
          {result.items.length === 0 ? (
            <Notice tone="info">{t("workQueueEmpty")}</Notice>
          ) : (
            <div className="overflow-x-auto rounded-lg border border-border">
              <table className="w-full border-collapse text-left text-sm">
                <caption className="sr-only">{t("queueTitle")}</caption>
                <thead>
                  <tr className="border-b border-border bg-muted">
                    <th scope="col" className="px-3 py-2 font-medium">
                      {t("organization")}
                    </th>
                    <th scope="col" className="px-3 py-2 font-medium">
                      {t("order")}
                    </th>
                    <th scope="col" className="px-3 py-2 font-medium">
                      {t("queueStatus")}
                    </th>
                    <th scope="col" className="px-3 py-2 font-medium">
                      {t("status")}
                    </th>
                    <th scope="col" className="px-3 py-2 font-medium">
                      {t("fulfillment")}
                    </th>
                    <th scope="col" className="px-3 py-2 font-medium">
                      {t("createdAt")}
                    </th>
                  </tr>
                </thead>
                <tbody>
                  {result.items.map((row) => (
                    <tr
                      key={`${row.organization.tenantId}-${row.order.orderId}`}
                      className="border-b border-border last:border-b-0"
                    >
                      <td className="px-3 py-2">
                        <a
                          className="font-medium text-primary underline-offset-4 hover:underline focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-ring"
                          href={`/orders/${row.organization.tenantId}?return=${encodeURIComponent(queueHref)}`}
                        >
                          {row.organization.displayName}
                        </a>
                        <p className="break-all font-mono text-xs text-muted-foreground">
                          {row.organization.tenantId}
                        </p>
                      </td>
                      <td className="px-3 py-2">
                        <a
                          className="break-all font-mono text-xs font-medium text-primary underline-offset-4 hover:underline focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-ring"
                          href={`/orders/${row.organization.tenantId}/${row.order.orderId}?return=${encodeURIComponent(queueHref)}`}
                        >
                          {row.order.orderId}
                        </a>
                        <p className="break-all font-mono text-xs text-muted-foreground">
                          {row.order.subscriptionId ?? t("notRecorded")}
                        </p>
                      </td>
                      <td className="px-3 py-2">
                        {Object.hasOwn(QUEUE_STATUS_LABELS, row.queueStatus)
                          ? t(QUEUE_STATUS_LABELS[row.queueStatus] as string)
                          : row.queueStatus}
                      </td>
                      <td className="px-3 py-2">
                        <StatusBadge labels={t.raw("ui.statuses")} status={row.order.status} />
                      </td>
                      <td className="px-3 py-2">
                        {row.order.fulfillmentStatus === null
                          ? t("notRecorded")
                          : Object.hasOwn(FULFILLMENT_LABELS, row.order.fulfillmentStatus)
                            ? t(FULFILLMENT_LABELS[row.order.fulfillmentStatus] as string)
                            : t("unknown")}
                      </td>
                      <td className="whitespace-nowrap px-3 py-2">
                        {formatTimestamp(row.order.createdAt, locale)}
                      </td>
                    </tr>
                  ))}
                </tbody>
              </table>
            </div>
          )}
          {result.cursor !== null || result.nextCursor !== null ? (
            <Pagination
              labels={t.raw("ui.pagination")}
              baseHref={result.baseHref}
              scope={result.scope}
              cursor={result.cursor}
              nextCursor={result.nextCursor}
            />
          ) : null}
        </div>
      ) : null}
    </section>
  );
}
