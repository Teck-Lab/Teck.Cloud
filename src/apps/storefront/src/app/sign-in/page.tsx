import { Notice } from "@teck/ui/blocks/notice";
import { Button } from "@teck/ui/components/button";
import { getTranslations } from "next-intl/server";

import { signInAction } from "./actions";

export async function generateMetadata() {
  const t = await getTranslations();
  return { title: t("signIn") };
}

interface SignInPageProps {
  readonly searchParams: Promise<Record<string, string | string[] | undefined>>;
}

export default async function SignInPage({ searchParams }: SignInPageProps) {
  const t = await getTranslations();

  const params = await searchParams;
  const failed = params.error !== undefined;
  const returnTo = typeof params.returnTo === "string" ? params.returnTo : "/";

  return (
    <section className="mx-auto flex w-full max-w-sm flex-col gap-6 py-10">
      <header className="flex flex-col gap-1">
        <p className="text-sm font-medium text-muted-foreground">{t("customerTitle")}</p>
        <h1 className="text-2xl font-semibold">{t("signIn")}</h1>
        <p className="text-sm text-muted-foreground">{t("customerSignIn")}</p>
      </header>

      {failed ? <Notice tone="error">{t("loginFailed")}</Notice> : null}

      <form action={signInAction} className="flex flex-col gap-4">
        <input type="hidden" name="returnTo" value={returnTo} />
        <Button type="submit" className="w-full">
          {t("continueKeycloak")}
        </Button>
      </form>

      <p className="text-xs text-muted-foreground">{t("switchHelp")}</p>
    </section>
  );
}
