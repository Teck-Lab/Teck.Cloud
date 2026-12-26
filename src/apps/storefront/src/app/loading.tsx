import { useTranslations } from "next-intl";
export default function Loading() {
  const t = useTranslations();

  return (
    <div className="space-y-4">
      <p role="status" className="text-sm text-muted-foreground">
        {t("loading")}
      </p>
    </div>
  );
}
