import { useTranslations } from "next-intl";
import { TextLink } from "@/components/text-link";

export default function NotFound() {
  const t = useTranslations();

  return (
    <div className="space-y-4">
      <h1 className="text-2xl font-semibold tracking-tight text-foreground">{t("notFound")}</h1>
      <p className="mt-2 text-sm text-muted-foreground">{t("notAvailable")}</p>
      <div className="mt-4 flex flex-wrap gap-4">
        <TextLink href="/catalog">{t("catalog")}</TextLink>
        <TextLink href="/orders">{t("orders")}</TextLink>
      </div>
    </div>
  );
}
