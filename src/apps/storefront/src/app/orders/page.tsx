import { OrderTable } from "@teck/ui/blocks/order-table";
import { Pagination } from "@teck/ui/blocks/pagination";
import { redirect } from "next/navigation";
import { getLocale, getTranslations } from "next-intl/server";
import { FailureNotice } from "@/components/failure-notice";
import { PageFrame, PageHeading } from "@/components/page-frame";
import { TextLink } from "@/components/text-link";
import { readCommerceGatewayBaseUrl } from "@/server/commerce/config";
import { createCommerceGateway } from "@/server/commerce/gateway";
import { loadCommerce } from "@/server/commerce/load";
import { toOrderTableRows } from "@/server/commerce/map";
import { readCursor } from "@/server/commerce/paging";
import { requireCommerceSession } from "@/server/commerce/session";

export const dynamic = "force-dynamic";

export default async function OrdersPage({
  searchParams,
}: {
  searchParams: Promise<Record<string, string | string[] | undefined>>;
}) {
  const t = await getTranslations();

  const { identity, paginationScope } = await requireCommerceSession("/orders");
  const query = await searchParams;
  const cursor = readCursor(query.cursor);

  if (cursor.kind === "invalid") {
    return (
      <PageFrame>
        <PageHeading eyebrow={t("commerce")} title={t("history")} description={t("recent")} />
        <FailureNotice kind="conflict" actionHref="/orders" actionLabel={t("firstPage")} />
      </PageFrame>
    );
  }

  const result = await loadCommerce(() =>
    createCommerceGateway({
      baseUrl: readCommerceGatewayBaseUrl(),
    }).listOrders(identity.accessToken, cursor.kind === "cursor" ? cursor.value : null),
  );

  if (!result.ok) {
    if (result.kind === "unauthorized") {
      redirect("/sign-in");
    }
    return (
      <PageFrame>
        <PageHeading eyebrow={t("commerce")} title={t("history")} description={t("recent")} />
        <FailureNotice kind={result.kind} actionHref="/orders" actionLabel={t("firstPage")} />
      </PageFrame>
    );
  }

  const rows = toOrderTableRows(result.value.items, await getLocale(), (tier) =>
    t(tier === "dedicated" || tier === "shared" ? tier : "other"),
  );
  const currentCursor = cursor.kind === "cursor" ? cursor.value : null;

  return (
    <PageFrame>
      <PageHeading eyebrow={t("commerce")} title={t("history")} description={t("paginationHelp")} />

      {rows.length === 0 ? (
        <div className="rounded-lg border border-border bg-card p-4 shadow-sm sm:p-5">
          <p className="text-sm text-muted-foreground">{t("noPurchases")}</p>
          <p className="mt-2 text-sm">
            <TextLink href="/catalog">{t("chooseDatabase")}</TextLink>
          </p>
        </div>
      ) : (
        <OrderTable labels={t.raw("ui")} rows={rows} />
      )}

      <div className="mt-4">
        <Pagination
          labels={t.raw("ui.pagination")}
          baseHref="/orders"
          scope={paginationScope}
          cursor={currentCursor}
          nextCursor={result.value.nextCursor}
        />
      </div>
    </PageFrame>
  );
}
