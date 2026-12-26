import { Notice } from "@teck/ui/blocks/notice";
import { OrderTable } from "@teck/ui/blocks/order-table";
import { Pagination } from "@teck/ui/blocks/pagination";
import { Button } from "@teck/ui/components/button";
import { Field } from "@teck/ui/components/field";
import { Input } from "@teck/ui/components/input";
import { Select } from "@teck/ui/components/select";
import { useLocale, useTranslations } from "next-intl";
import type { ReactNode } from "react";
import { MESSAGES, type OrdersLoadResult, toOrderRows } from "@/server/commerce/types";

type OrdersViewProps = {
  result: OrdersLoadResult;
  tenantInput?: string | null;
};

function TenantForm({ defaultValue, invalid }: { defaultValue: string; invalid?: boolean }) {
  const t = useTranslations();

  const tenants: Record<string, string> | null = process.env.COMMERCE_ADMIN_TENANTS
    ? JSON.parse(process.env.COMMERCE_ADMIN_TENANTS)
    : null;
  return (
    <form
      action="/orders"
      method="get"
      className="flex flex-col gap-3 rounded-lg border border-border bg-card p-4 sm:flex-row sm:items-end"
    >
      <div className="min-w-0 flex-1">
        <Field label={tenants ? t("tenant") : t("tenantUuid")} htmlFor="tenant-id">
          {tenants ? (
            <Select
              key={defaultValue}
              id="tenant-id"
              name="tenantId"
              required
              defaultValue={defaultValue || undefined}
              placeholder={t("chooseTenant")}
              options={Object.entries(tenants).map(([label, value]) => ({ label, value }))}
            />
          ) : (
            <Input
              id="tenant-id"
              name="tenantId"
              defaultValue={defaultValue}
              required
              autoComplete="off"
              spellCheck={false}
              placeholder="00000000-0000-0000-0000-000000000000"
              aria-invalid={invalid === true}
              aria-describedby="tenant-id-help"
            />
          )}
        </Field>
        {!tenants && (
          <p id="tenant-id-help" className="mt-1 text-xs text-muted-foreground">
            {t("tenantHelp")}
          </p>
        )}
      </div>
      <div className="flex items-center gap-2">
        <Button type="submit">{t("openTenant")}</Button>
        {defaultValue.length > 0 ? (
          <a className="text-sm text-muted-foreground underline" href="/orders">
            {t("clear")}
          </a>
        ) : null}
      </div>
    </form>
  );
}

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
            <OrderTable
              labels={t.raw("ui")}
              rows={toOrderRows(result.items, result.tenantId, locale).map((row) => ({
                ...row,
                tier:
                  locale === "da" && (row.tier === "shared" || row.tier === "dedicated")
                    ? t(row.tier)
                    : row.tier,
              }))}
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
