"use client";

import { Notice } from "@teck/ui/blocks/notice";
import { Button } from "@teck/ui/components/button";
import { useTranslations } from "next-intl";
import { TextLink } from "@/components/text-link";

export default function ErrorPage({
  reset,
}: {
  error: Error & { digest?: string };
  reset: () => void;
}) {
  const t = useTranslations();

  return (
    <div className="space-y-4">
      <h1 className="text-2xl font-semibold tracking-tight text-foreground">
        {t("commerceUnavailable")}
      </h1>
      <p className="mt-2 text-sm text-muted-foreground">{t("viewFailed")}</p>
      <div className="mt-4">
        <Notice tone="error">{t("retryHelp")}</Notice>
      </div>
      <div className="mt-4 flex flex-wrap items-center gap-3">
        <Button type="button" onClick={() => reset()}>
          {t("retry")}
        </Button>
        <TextLink href="/catalog">{t("goCatalog")}</TextLink>
      </div>
    </div>
  );
}
