"use client";
import { ApplicationBreadcrumb, ApplicationMenu } from "@teck/ui/blocks/application-menu";
import Link from "next/link";
import { usePathname } from "next/navigation";
import { useTranslations } from "next-intl";

const routes = {
  dashboard: "/",
  orders: "/orders",
  offers: "/offers",
} as const;

type RouteKey = keyof typeof routes;

const icons: Record<RouteKey, "dashboard" | "orders" | "catalog"> = {
  dashboard: "dashboard",
  orders: "orders",
  offers: "catalog",
};

export function Navigation() {
  const pathname = usePathname();
  const t = useTranslations();
  function item(key: RouteKey) {
    return {
      icon: icons[key],
      label: t(key),
      link: <Link href={routes[key]} />,
      active: pathname === routes[key] || pathname.startsWith(`${routes[key]}/`),
    };
  }
  return (
    <ApplicationMenu
      label={t("admin")}
      section={t("ui.platform")}
      items={[item("dashboard"), item("orders"), item("offers")]}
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
