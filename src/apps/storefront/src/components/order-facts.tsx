import { Notice } from "@teck/ui/blocks/notice";
import { StatusBadge } from "@teck/ui/blocks/status-badge";
import { useLocale, useTranslations } from "next-intl";
import type { ReactNode } from "react";
import type { OrderDetailView } from "@/commerce/contracts";
import {
  addOnsLabel,
  canDownloadLicense,
  formatMoney,
  formatTimestamp,
} from "@/commerce/contracts";
import { ActionLink } from "@/components/text-link";

function Fact({ label, children }: { label: string; children: ReactNode }) {
  return (
    <div>
      <dt className="text-xs font-medium uppercase tracking-wide text-muted-foreground">{label}</dt>
      <dd className="mt-1 text-sm text-foreground">{children}</dd>
    </div>
  );
}

export function OrderFacts({
  order,
  checkoutNotice,
}: {
  order: OrderDetailView;
  checkoutNotice?: string | null;
}) {
  const locale = useLocale();
  const t = useTranslations();

  const licenseAvailable = canDownloadLicense(order);

  return (
    <section
      aria-labelledby="order-summary-heading"
      className="rounded-lg border border-border bg-card p-4 shadow-sm sm:p-5"
    >
      <div className="flex flex-wrap items-center justify-between gap-3">
        <div className="min-w-0">
          <p className="text-xs font-medium uppercase tracking-wide text-muted-foreground">
            {t("order")}
          </p>
          <h2
            id="order-summary-heading"
            className="mt-1 break-all text-lg font-semibold text-card-foreground"
          >
            {order.id}
          </h2>
        </div>
        <StatusBadge labels={t.raw("ui.statuses")} status={order.status} />
      </div>

      {checkoutNotice === undefined || checkoutNotice === null ? null : (
        <div className="mt-3">
          <Notice tone="info">{checkoutNotice}</Notice>
        </div>
      )}

      <dl className="mt-4 grid gap-4 sm:grid-cols-3">
        <Fact label={t("plan")}>
          {t(order.tier === "dedicated" || order.tier === "shared" ? order.tier : "other")}
        </Fact>
        <Fact label={t("addons")}>
          {order.addOnCodes.length
            ? addOnsLabel(
                order.addOnCodes.map((code) =>
                  code === "replicaReadAccess" ? t("replica") : code,
                ),
              )
            : t("none")}
        </Fact>
        <Fact label={t("total")}>{formatMoney(order.total, locale)}</Fact>
        <Fact label={t("orderRevision")}>{order.revision}</Fact>
        <Fact label={t("created")}>
          <time dateTime={order.createdAt}>{formatTimestamp(order.createdAt, locale)}</time>
        </Fact>
        <Fact label={t("updated")}>
          <time dateTime={order.updatedAt}>{formatTimestamp(order.updatedAt, locale)}</time>
        </Fact>
      </dl>

      <div className="mt-5 border-t border-border pt-4">
        <h3 className="text-sm font-semibold text-foreground">{t("license")}</h3>
        {licenseAvailable && order.license !== null ? (
          <div className="mt-2 space-y-3">
            <dl className="grid gap-4 sm:grid-cols-3">
              <Fact label={t("signingKey")}>{order.license.keyId}</Fact>
              <Fact label={t("licenseRevision")}>{order.license.revision}</Fact>
              <Fact label={t("expires")}>
                <time dateTime={order.license.expiresAt}>
                  {formatTimestamp(order.license.expiresAt, locale)}
                </time>
              </Fact>
            </dl>
            <ActionLink href={`/orders/${encodeURIComponent(order.id)}/license`}>
              {t("download")}
            </ActionLink>
          </div>
        ) : (
          <p className="mt-2 text-sm text-muted-foreground">{t("licenseHelp")}</p>
        )}
      </div>
    </section>
  );
}
