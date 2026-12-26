import { useTranslations } from "next-intl";
export default function Dashboard() {
  const t = useTranslations();

  return (
    <section className="mx-auto flex w-full max-w-3xl flex-col gap-6 px-6 py-12">
      <header className="flex flex-col gap-2">
        <p className="text-xs font-medium uppercase tracking-wide text-muted-foreground">
          {t("staff")}
        </p>
        <h1 className="text-3xl font-semibold tracking-tight text-foreground">
          {t("administration")}
        </h1>
        <p className="max-w-xl text-sm text-muted-foreground">{t("welcome")}</p>
      </header>

      <div className="rounded-lg border border-border bg-card p-5">
        <h2 className="text-sm font-medium text-foreground">{t("orders")}</h2>
        <p className="mt-1 text-sm text-muted-foreground">{t("reviewOrders")}</p>
        <a
          className="mt-4 inline-flex items-center rounded-md bg-primary px-4 py-2 text-sm font-medium text-primary-foreground hover:opacity-90 focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-ring"
          href="/orders"
        >
          {t("viewOrders")}
        </a>
      </div>
    </section>
  );
}
