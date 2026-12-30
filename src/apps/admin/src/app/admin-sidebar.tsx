"use client";
import { ApplicationSidebar } from "@teck/ui/blocks/application-sidebar";
import { SearchField } from "@teck/ui/blocks/search-field";
import { Badge } from "@teck/ui/components/badge";
import {
  Dialog,
  DialogContent,
  DialogDescription,
  DialogHeader,
  DialogTitle,
} from "@teck/ui/components/dialog";
import { useSidebar } from "@teck/ui/components/sidebar";
import { useRouter } from "next/navigation";
import { useTranslations } from "next-intl";
import { useCallback, useEffect, useMemo, useRef, useState } from "react";
import { Navigation } from "./navigation";
import { createSearch } from "./search";
import { signOutAction } from "./sign-in/actions";

export function AdminSidebar({ name, email }: { name?: string; email?: string }) {
  const { isMobile, open, setOpen, setOpenMobile } = useSidebar();
  const input = useRef<HTMLInputElement>(null);
  const pendingFocus = useRef(false);
  const focusSearch = useCallback(() => {
    if (input.current) {
      input.current.focus();
      input.current.select();
    } else {
      pendingFocus.current = true;
      if (isMobile) setOpenMobile(true);
      else setOpen(true);
    }
  }, [isMobile, setOpen, setOpenMobile]);

  const attachInput = useCallback((element: HTMLInputElement | null) => {
    input.current = element;
    if (element && pendingFocus.current) {
      pendingFocus.current = false;
      element.focus();
    }
  }, []);

  useEffect(() => {
    function handleShortcut(event: KeyboardEvent) {
      if ((event.metaKey || event.ctrlKey) && event.key.toLowerCase() === "k") {
        event.preventDefault();
        focusSearch();
      }
    }
    document.addEventListener("keydown", handleShortcut);
    return () => document.removeEventListener("keydown", handleShortcut);
  }, [focusSearch]);
  const t = useTranslations();
  const router = useRouter();
  const [example, setExample] = useState<{ title: string; description: string } | null>(null);
  const search = useMemo(
    () =>
      createSearch([
        { title: t("dashboard"), description: t("administration"), href: "/" },
        { title: t("orders"), description: t("reviewOrders"), href: "/orders" },
        { title: t("offers"), description: t("reviewOffers"), href: "/offers" },
        { title: "Nordlys Studio", description: t("sampleTenant"), badge: t("demo") },
        { title: "Emil Jensen", description: t("sampleCustomer"), badge: t("demo") },
        { title: t("sampleOrder"), description: "Nordlys Studio · PostgreSQL", badge: t("demo") },
      ]),
    [t],
  );
  return (
    <>
      <ApplicationSidebar
        app={t("admin")}
        labels={t.raw("ui")}
        profile={{ name, email }}
        onLogout={signOutAction}
        search={
          <SearchField
            inputRef={attachInput}
            onExpand={!isMobile && !open ? focusSearch : undefined}
            label={t("search")}
            empty={t("noMatches")}
            search={search}
            onSelect={(item) => {
              setOpenMobile(false);
              if (item.href) router.push(item.href);
              else setExample(item);
            }}
          />
        }
      >
        <Navigation />
      </ApplicationSidebar>
      {example && (
        <Dialog
          open
          onOpenChange={(open) => {
            if (!open) setExample(null);
          }}
        >
          <DialogContent closeLabel={t("closePreview")}>
            <DialogHeader>
              <Badge variant="outline">{t("demo")}</Badge>
              <DialogTitle>{example.title}</DialogTitle>
              <DialogDescription>{example.description}</DialogDescription>
            </DialogHeader>
          </DialogContent>
        </Dialog>
      )}
    </>
  );
}
