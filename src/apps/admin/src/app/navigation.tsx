"use client";
import { ApplicationBreadcrumb, ApplicationMenu } from "@teck/ui/blocks/application-menu";
import Link from "next/link";
import { usePathname } from "next/navigation";
import { useTranslations } from "next-intl";

const routes = {
  dashboard: "/",
  orders: "/orders",
} as const;

export function Navigation() {
  const pathname = usePathname();
  const t = useTranslations();
  function item(icon: keyof typeof routes) {
    const href = routes[icon];
    return {
      icon,
      label: t(icon),
      link: <Link href={href} />,
      active: pathname === href || pathname.startsWith(`${href}/`),
    };
  }
  return (
    <ApplicationMenu
      label={t("admin")}
      section={t("ui.platform")}
      items={[item("dashboard"), item("orders")]}
    />
  );
}

export function PageBreadcrumb() {
  const pathname = usePathname();
  const t = useTranslations();
  const detail = pathname.startsWith(`${routes.orders}/`);
  const current = Object.entries(routes).find(([, href]) => href === pathname);
  if (!detail && !current) return null;
  return (
    <ApplicationBreadcrumb
      label={t("ui.breadcrumbs")}
      app={t("admin")}
      parent={detail ? <Link href={routes.orders}>{t("orders")}</Link> : undefined}
      page={detail ? t("order") : t(current?.[0] ?? "dashboard")}
    />
  );
}
