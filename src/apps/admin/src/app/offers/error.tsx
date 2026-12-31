"use client";

import { Notice } from "@teck/ui/blocks/notice";
import { Button } from "@teck/ui/components/button";
import { useTranslations } from "next-intl";

type OffersErrorProps = {
  error: Error & { digest?: string };
  reset: () => void;
};

export default function OffersError({ reset }: OffersErrorProps) {
  const t = useTranslations();

  return (
    <section className="mx-auto flex w-full max-w-5xl flex-col gap-4 px-6 py-10">
      <h1 className="text-2xl font-semibold tracking-tight text-foreground">{t("offers")}</h1>
      <Notice tone="error">{t("offersFailed")}</Notice>
      <div className="flex items-center gap-3">
        <Button type="button" onClick={reset}>
          {t("retry")}
        </Button>
        <a className="text-sm underline" href="/offers">
          {t("chooseTenant")}
        </a>
      </div>
    </section>
  );
}
