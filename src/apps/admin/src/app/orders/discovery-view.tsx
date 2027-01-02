import { Notice } from "@teck/ui/blocks/notice";
import { Button } from "@teck/ui/components/button";
import { Field } from "@teck/ui/components/field";
import { Input } from "@teck/ui/components/input";
import { useTranslations } from "next-intl";
import type { ReactNode } from "react";
import {
  MESSAGES,
  type OrderLookupResult,
  type OrganizationSearchResult,
  organizationLookupHref,
  organizationSearchHref,
} from "@/server/commerce/types";

type DiscoveryViewProps = {
  search?: OrganizationSearchResult | null;
  searchInput?: string;
  lookup?: OrderLookupResult | null;
  lookupInput?: string;
};

function StateNotice({ children }: { children: ReactNode }) {
  return <Notice tone="error">{children}</Notice>;
}

function AuthFailure({
  result,
}: {
  result:
    | { kind: "unauthorized" }
    | { kind: "forbidden" }
    | { kind: "unavailable" }
    | { kind: "error"; message?: string };
}) {
  const t = useTranslations();
  if (result.kind === "unauthorized") {
    return (
      <div className="flex flex-col gap-3">
        <StateNotice>{t(MESSAGES.unauthorized)}</StateNotice>
        <a className="text-sm underline" href="/sign-in">
          {t("signIn")}
        </a>
      </div>
    );
  }
  if (result.kind === "forbidden") return <StateNotice>{t(MESSAGES.forbidden)}</StateNotice>;
  if (result.kind === "unavailable") return <StateNotice>{t(MESSAGES.unavailable)}</StateNotice>;
  return <StateNotice>{t(result.message ?? MESSAGES.genericError)}</StateNotice>;
}

export function DiscoveryView({
  search = null,
  searchInput = "",
  lookup = null,
  lookupInput = "",
}: DiscoveryViewProps) {
  const t = useTranslations();
  const searchValue = search?.kind === "ok" ? search.query : searchInput;
  const lookupValue = lookupInput;
  const searchHref =
    search?.kind === "ok" ? organizationSearchHref(search.query, search.cursor) : null;
  const lookupDestination = organizationLookupHref(lookupInput);
  const lookupHref = lookupDestination ?? "/orders";

  return (
    <section className="mx-auto flex w-full max-w-5xl flex-col gap-6 px-6 py-10">
      <header className="flex flex-col gap-1">
        <p className="text-xs font-medium uppercase tracking-wide text-muted-foreground">
          {t("administration")}
        </p>
        <h1 className="text-2xl font-semibold tracking-tight text-foreground">{t("orders")}</h1>
        <p className="max-w-2xl text-sm text-muted-foreground">{t("discoveryHelp")}</p>
      </header>

      <div className="grid gap-4 lg:grid-cols-2">
        <form
          action="/orders"
          method="get"
          className="flex flex-col gap-3 rounded-lg border border-border bg-card p-4"
        >
          <h2 className="text-base font-medium text-foreground">{t("searchByName")}</h2>
          <Field label={t("organizationName")} htmlFor="organization-name">
            <Input
              id="organization-name"
              name="name"
              defaultValue={searchValue}
              required
              minLength={2}
              maxLength={100}
              autoComplete="off"
              spellCheck={false}
              aria-describedby="organization-name-help"
            />
          </Field>
          <p id="organization-name-help" className="text-xs text-muted-foreground">
            {t("organizationNameHelp")}
          </p>
          <div>
            <Button type="submit">{t("searchOrganizations")}</Button>
          </div>
        </form>

        <form
          action="/orders"
          method="get"
          className="flex flex-col gap-3 rounded-lg border border-border bg-card p-4"
        >
          <h2 className="text-base font-medium text-foreground">{t("exactOrderId")}</h2>
          <Field label={t("exactOrderId")} htmlFor="exact-order-id">
            <Input
              id="exact-order-id"
              name="orderId"
              defaultValue={lookupValue}
              required
              minLength={36}
              maxLength={36}
              autoComplete="off"
              spellCheck={false}
              placeholder="00000000-0000-0000-0000-000000000000"
              aria-describedby="exact-order-id-help"
            />
          </Field>
          <p id="exact-order-id-help" className="text-xs text-muted-foreground">
            {t("exactOrderIdHelp")}
          </p>
          <div>
            <Button type="submit">{t("lookupOrder")}</Button>
          </div>
        </form>
      </div>

      <div>
        <a
          className="text-sm font-medium text-primary underline-offset-4 hover:underline"
          href="/orders/queue"
        >
          {t("openQueue")}
        </a>
      </div>

      {search !== null ? (
        <section className="flex flex-col gap-3" aria-live="polite">
          <h2 className="text-base font-medium text-foreground">
            {search.kind === "ok" ? t("searchResults", { name: search.query }) : t("searchByName")}
          </h2>
          {search.kind === "ok" ? (
            <>
              {search.items.length === 0 ? (
                <Notice tone="info">{t("noOrganizations")}</Notice>
              ) : (
                <ul className="flex flex-col divide-y divide-border rounded-lg border border-border bg-card">
                  {search.items.map((organization) => (
                    <li
                      key={organization.tenantId}
                      className="flex flex-wrap items-center justify-between gap-3 p-4"
                    >
                      <div className="min-w-0">
                        <p className="font-medium text-foreground">{organization.displayName}</p>
                        <p className="break-all font-mono text-xs text-muted-foreground">
                          {organization.tenantId}
                        </p>
                      </div>
                      <a
                        className="text-sm font-medium text-primary underline-offset-4 hover:underline focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-ring"
                        href={`/orders/${organization.tenantId}?return=${encodeURIComponent(searchHref ?? search.baseHref)}`}
                      >
                        {t("openWorkspace")}
                      </a>
                    </li>
                  ))}
                </ul>
              )}
              {search.nextCursor !== null ? (
                <a
                  className="text-sm underline"
                  href={`${search.baseHref}${search.baseHref.includes("?") ? "&" : "?"}cursor=${encodeURIComponent(search.nextCursor)}`}
                >
                  {t("ui.pagination.next")}
                </a>
              ) : null}
            </>
          ) : search.kind === "invalid" ? (
            <StateNotice>{t(search.message)}</StateNotice>
          ) : search.kind === "cursorRejected" ? (
            <div className="flex flex-col gap-3">
              <StateNotice>{t(search.message)}</StateNotice>
              <a className="text-sm underline" href={search.firstPageHref}>
                {t("firstPage")}
              </a>
            </div>
          ) : (
            <AuthFailure result={search} />
          )}
        </section>
      ) : null}

      {lookup !== null ? (
        <section className="flex flex-col gap-3" aria-live="polite">
          <h2 className="text-base font-medium text-foreground">{t("lookupResult")}</h2>
          {lookup.kind === "ok" ? (
            <div className="flex flex-col gap-3 rounded-lg border border-border bg-card p-4">
              <div>
                <p className="font-medium text-foreground">{lookup.organization.displayName}</p>
                <p className="break-all font-mono text-xs text-muted-foreground">
                  {lookup.organization.tenantId}
                </p>
              </div>
              <div className="flex flex-wrap gap-4">
                <a
                  className="text-sm font-medium text-primary underline-offset-4 hover:underline"
                  href={`/orders/${lookup.organization.tenantId}?return=${encodeURIComponent(lookupHref)}`}
                >
                  {t("openWorkspace")}
                </a>
                {lookupDestination !== null ? (
                  <a
                    className="text-sm font-medium text-primary underline-offset-4 hover:underline"
                    href={`/orders/${lookup.organization.tenantId}/${lookupInput}?return=${encodeURIComponent(lookupHref)}`}
                  >
                    {t("lookupOrderLink")}
                  </a>
                ) : null}
              </div>
            </div>
          ) : lookup.kind === "invalid" ? (
            <StateNotice>{t(lookup.message)}</StateNotice>
          ) : lookup.kind === "notFound" ? (
            <StateNotice>{t(MESSAGES.lookupNotFound)}</StateNotice>
          ) : (
            <AuthFailure result={lookup} />
          )}
        </section>
      ) : null}
    </section>
  );
}
