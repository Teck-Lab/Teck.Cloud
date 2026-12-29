import { Notice } from "@teck/ui/blocks/notice";
import { useLocale, useTranslations } from "next-intl";
import type { ReactNode } from "react";
import { TenantForm } from "@/app/tenant-form";
import {
  type CatalogLoadResult,
  formatMoney,
  formatProductFamily,
  MESSAGES,
} from "@/server/commerce/types";
import type { AdminAddOnView, AdminOfferView } from "@/server/commerce/validate";

type OffersViewProps = {
  result: CatalogLoadResult;
  tenantInput?: string | null;
};

function StateNotice({ children }: { children: ReactNode }) {
  return <Notice tone="error">{children}</Notice>;
}

function Fact({ label, children }: { label: string; children: ReactNode }) {
  return (
    <div className="min-w-0">
      <dt className="text-xs uppercase tracking-wide text-muted-foreground">{label}</dt>
      <dd className="mt-1 break-words text-sm text-foreground">{children}</dd>
    </div>
  );
}

function AddOnRow({ addOn }: { addOn: AdminAddOnView }) {
  const locale = useLocale();
  const t = useTranslations();
  return (
    <li className="rounded-md border border-border bg-background px-3 py-2">
      <div className="flex flex-wrap items-baseline justify-between gap-2">
        <span className="text-sm font-medium text-foreground">{addOn.displayName}</span>
        <span className="font-mono text-xs text-muted-foreground">{addOn.code}</span>
      </div>
      <dl className="mt-2 flex flex-wrap gap-x-6 gap-y-1 text-xs">
        <div className="flex items-baseline gap-1">
          <dt className="text-muted-foreground">{t("productFamily")}</dt>
          <dd className="text-foreground">
            {formatProductFamily(addOn.productFamilyId, t("familyUnavailable"))}
          </dd>
        </div>
        <div className="flex items-baseline gap-1">
          <dt className="text-muted-foreground">{t("price")}</dt>
          <dd className="tabular-nums text-foreground">{formatMoney(addOn.price, locale)}</dd>
        </div>
      </dl>
    </li>
  );
}

function OfferCard({ offer, headingId }: { offer: AdminOfferView; headingId: string }) {
  const locale = useLocale();
  const t = useTranslations();

  return (
    <article aria-labelledby={headingId} className="rounded-lg border border-border bg-card p-4">
      <header>
        <h3 id={headingId} className="text-base font-medium text-foreground">
          {offer.displayName}
        </h3>
      </header>
      <dl className="mt-3 grid gap-3 sm:grid-cols-2 lg:grid-cols-4">
        <Fact label={t("productFamily")}>
          {formatProductFamily(offer.productFamilyId, t("familyUnavailable"))}
        </Fact>
        <Fact label={t("offerId")}>
          <span className="break-all font-mono text-xs">{offer.offerId}</span>
        </Fact>
        <Fact label={t("tier")}>{offer.tier === "dedicated" ? t("dedicated") : t("shared")}</Fact>
        <Fact label={t("price")}>{formatMoney(offer.basePrice, locale)}</Fact>
      </dl>
      {offer.addOns.length > 0 ? (
        <div className="mt-4 border-t border-border pt-3">
          <h4 className="text-sm font-medium text-foreground">{t("eligibleAddOns")}</h4>
          <ul className="mt-2 flex flex-col gap-2">
            {offer.addOns.map((addOn) => (
              <AddOnRow key={addOn.code} addOn={addOn} />
            ))}
          </ul>
        </div>
      ) : null}
    </article>
  );
}

export function OffersView({ result, tenantInput }: OffersViewProps) {
  const t = useTranslations();
  const defaultValue = tenantInput ?? (result.kind === "ok" ? result.tenantId : "");

  return (
    <section className="mx-auto flex w-full max-w-5xl flex-col gap-6 px-6 py-10">
      <header className="flex flex-col gap-1">
        <p className="text-xs font-medium uppercase tracking-wide text-muted-foreground">
          {t("administration")}
        </p>
        <h1 className="text-2xl font-semibold tracking-tight text-foreground">{t("offers")}</h1>
        <p className="max-w-2xl text-sm text-muted-foreground">{t("selectOffers")}</p>
      </header>

      <TenantForm
        key={defaultValue}
        action="/offers"
        defaultValue={defaultValue}
        invalid={result.kind === "invalidTenant"}
      />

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

      {result.kind === "unavailable" ? <StateNotice>{t(MESSAGES.unavailable)}</StateNotice> : null}

      {result.kind === "error" ? <StateNotice>{t(result.message)}</StateNotice> : null}

      {result.kind === "ok" ? (
        <div className="flex flex-col gap-4">
          <div className="flex flex-wrap items-center justify-between gap-2">
            <h2 className="text-base font-medium text-foreground">
              {t("tenant")} {result.tenantId}
            </h2>
            <a
              className="text-sm text-muted-foreground underline"
              href={`/orders?tenantId=${encodeURIComponent(result.tenantId)}`}
            >
              {t("viewTenantOrders")}
            </a>
          </div>
          <ul className="flex flex-col gap-4">
            {result.offers.map((offer, index) => (
              <li key={offer.offerId}>
                <OfferCard offer={offer} headingId={`offer-${index}`} />
              </li>
            ))}
          </ul>
        </div>
      ) : null}
    </section>
  );
}
