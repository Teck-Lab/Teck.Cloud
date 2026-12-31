import { Notice } from "@teck/ui/blocks/notice";
import { Pagination } from "@teck/ui/blocks/pagination";
import { useLocale, useTranslations } from "next-intl";
import type { ReactNode } from "react";
import { TenantForm } from "@/app/tenant-form";
import { MESSAGES, type OrdersLoadResult, toOrderRows } from "@/server/commerce/types";
import { OrdersTable } from "./orders-table";

type OrdersViewProps = {
  result: OrdersLoadResult;
  tenantInput?: string | null;
};

function StateNotice({ children }: { children: ReactNode }) {
  return <Notice tone="error">{children}</Notice>;
}

export function OrdersView({ result, tenantInput }: OrdersViewProps) {
  const locale = useLocale();
  const t = useTranslations();

  const defaultValue = tenantInput ?? (result.kind === "ok" ? result.tenantId : "");

  return (
    <section className="mx-auto flex w-full max-w-5xl flex-col gap-6 px-6 py-10">
      <header className="flex flex-col gap-1">
        <p className="text-xs font-medium uppercase tracking-wide text-muted-foreground">
          {t("administration")}
        </p>
        <h1 className="text-2xl font-semibold tracking-tight text-foreground">{t("orders")}</h1>
        <p className="max-w-2xl text-sm text-muted-foreground">{t("selectOrders")}</p>
      </header>

      <TenantForm
        key={defaultValue}
        action="/orders"
        defaultValue={defaultValue}
        invalid={result.kind === "invalidTenant"}
      />

      {result.kind === "selectTenant" ? (
        <Notice tone="info">{t(MESSAGES.selectTenant)}</Notice>
      ) : null}

      {result.kind === "invalidTenant" ? <StateNotice>{t(result.message)}</StateNotice> : null}

      {result.kind === "unauthorized" ? (
        <div className="flex flex-col gap-3">
          <StateNotice>{t(MESSAGES.unauthorized)}</StateNotice>
          <a className="text-sm underline" href="/sign-in">
            {t("signIn")}
          </a>
        </div>
      ) : null}

      {result.kind === "forbidden" ? <StateNotice>{t(MESSAGES.forbidden)}</StateNotice> : null}

      {result.kind === "notFound" ? <StateNotice>{t(result.message)}</StateNotice> : null}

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
          <div className="flex flex-wrap items-center justify-between gap-2">
            <h2 className="text-base font-medium text-foreground">
              {t("tenant")} {result.tenantId}
            </h2>
            <a className="text-sm text-muted-foreground underline" href={result.baseHref}>
              {t("firstPage")}
            </a>
          </div>
          {result.items.length === 0 ? (
            <Notice tone="info">{t("noOrders")}</Notice>
          ) : (
            <OrdersTable
              rows={toOrderRows(result.items, result.tenantId, locale, t("familyUnavailable")).map(
                (row) => ({
                  ...row,
                  tier: row.tier === "shared" || row.tier === "dedicated" ? t(row.tier) : row.tier,
                }),
              )}
            />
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
