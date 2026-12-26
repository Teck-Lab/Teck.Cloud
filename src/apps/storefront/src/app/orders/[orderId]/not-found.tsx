import { useTranslations } from "next-intl";
import { PageFrame, PageHeading } from "@/components/page-frame";
import { TextLink } from "@/components/text-link";

export default function OrderNotFound() {
  const t = useTranslations();

  return (
    <PageFrame>
      <PageHeading
        eyebrow={t("commerce")}
        title={t("orderNotFound")}
        description={t("orderMissing")}
      />
      <p className="text-sm text-muted-foreground">{t("recoverySafe")}</p>
      <div className="mt-4 flex flex-wrap gap-4">
        <TextLink href="/basket">{t("backToBasket")}</TextLink>
        <TextLink href="/orders">{t("history")}</TextLink>
      </div>
    </PageFrame>
  );
}
