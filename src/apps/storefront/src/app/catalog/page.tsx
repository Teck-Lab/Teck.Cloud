import { redirect } from "next/navigation";
import { getTranslations } from "next-intl/server";
import { BasketEditor } from "@/components/basket-editor";
import { FailureNotice } from "@/components/failure-notice";
import { PageFrame, PageHeading } from "@/components/page-frame";
import { TextLink } from "@/components/text-link";
import { putBasketAction } from "@/server/commerce/basket-actions";
import { readCommerceGatewayBaseUrl } from "@/server/commerce/config";
import { createCommerceGateway } from "@/server/commerce/gateway";
import { loadCommerce } from "@/server/commerce/load";
import { toBasketView, toOffers } from "@/server/commerce/map";
import { requireCommerceSession } from "@/server/commerce/session";

export const dynamic = "force-dynamic";

export default async function CatalogPage() {
  const t = await getTranslations();

  const { identity } = await requireCommerceSession("/catalog");

  const [catalogResult, basketResult] = await Promise.all([
    loadCommerce(() =>
      createCommerceGateway({
        baseUrl: readCommerceGatewayBaseUrl(),
      }).getCatalog(identity.accessToken),
    ),
    loadCommerce(() =>
      createCommerceGateway({
        baseUrl: readCommerceGatewayBaseUrl(),
      }).getBasket(identity.accessToken),
    ),
  ]);

  if (!catalogResult.ok) {
    if (catalogResult.kind === "unauthorized") {
      redirect("/sign-in");
    }
    return (
      <PageFrame>
        <PageHeading eyebrow={t("commerce")} title={t("plans")} description={t("choosePlan")} />
        <FailureNotice kind={catalogResult.kind} actionHref="/catalog" />
      </PageFrame>
    );
  }

  if (!basketResult.ok) {
    if (basketResult.kind === "unauthorized") {
      redirect("/sign-in");
    }
    return (
      <PageFrame>
        <PageHeading eyebrow={t("commerce")} title={t("plans")} description={t("choosePlan")} />
        <FailureNotice kind={basketResult.kind} actionHref="/catalog" />
      </PageFrame>
    );
  }

  return (
    <PageFrame>
      <PageHeading eyebrow={t("commerce")} title={t("plans")} description={t("pricing")} />
      <BasketEditor
        key={identity.scope}
        catalog={toOffers(catalogResult.value)}
        basket={toBasketView(basketResult.value)}
        scope={identity.scope}
        save={putBasketAction}
        refreshHref="/catalog"
      />
      <p className="mt-6 text-sm text-muted-foreground">
        {t("ordersAvailable")} <TextLink href="/orders">{t("historyLink")}</TextLink>.
      </p>
    </PageFrame>
  );
}
