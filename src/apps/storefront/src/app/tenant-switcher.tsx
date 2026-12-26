"use client";

// Adapted from shadcn/ui sidebar-07's team switcher, MIT.
import {
  DropdownMenu,
  DropdownMenuContent,
  DropdownMenuGroup,
  DropdownMenuItem,
  DropdownMenuLabel,
  DropdownMenuShortcut,
  DropdownMenuTrigger,
} from "@teck/ui/components/dropdown-menu";
import {
  SidebarMenu,
  SidebarMenuButton,
  SidebarMenuItem,
  useSidebar,
} from "@teck/ui/components/sidebar";
import {
  AudioWaveformIcon,
  ChevronsUpDownIcon,
  CommandIcon,
  GalleryVerticalEndIcon,
} from "lucide-react";
import { useTranslations } from "next-intl";
import { useState, useTransition } from "react";
import { switchTenantAction } from "./sign-in/actions";

const logos = [GalleryVerticalEndIcon, AudioWaveformIcon, CommandIcon];

export function TenantSwitcher({
  memberships,
  selected,
}: {
  memberships: readonly { id: string; alias: string }[];
  selected: string;
}) {
  const t = useTranslations();
  const [open, setOpen] = useState(false);
  const [pending, startTransition] = useTransition();
  const { isMobile } = useSidebar();
  const index = memberships.findIndex((member) => member.id === selected);
  const active = memberships[index];
  if (!active) return null;
  const ActiveLogo = logos[index % logos.length] ?? GalleryVerticalEndIcon;
  function switchTo(id: string) {
    if (id === selected || pending) return;
    const data = new FormData();
    data.set("organization", id);
    startTransition(() => switchTenantAction(data));
  }
  return (
    <SidebarMenu>
      <SidebarMenuItem>
        <DropdownMenu open={open} onOpenChange={setOpen}>
          <DropdownMenuTrigger
            id="active-tenant"
            aria-label={t("tenant")}
            disabled={pending}
            render={
              <SidebarMenuButton
                size="lg"
                className="aria-expanded:bg-sidebar-accent aria-expanded:text-sidebar-accent-foreground"
              />
            }
          >
            <span
              aria-hidden="true"
              className="flex aspect-square size-8 shrink-0 items-center justify-center rounded-lg bg-sidebar-primary text-sidebar-primary-foreground"
            >
              <ActiveLogo className="size-4" />
            </span>
            <div className="grid flex-1 text-left text-sm leading-tight">
              <span className="truncate font-medium">{active.alias}</span>
              <span className="truncate text-xs">{t("shopTitle")}</span>
            </div>
            <ChevronsUpDownIcon className="ml-auto" aria-hidden="true" />
          </DropdownMenuTrigger>
          <DropdownMenuContent
            className="w-(--anchor-width) min-w-56 rounded-lg text-sidebar-foreground"
            onKeyDown={(event) => {
              if (event.altKey || event.ctrlKey || event.metaKey || !/^[1-9]$/.test(event.key))
                return;
              const member = memberships[Number(event.key) - 1];
              if (member) {
                event.preventDefault();
                setOpen(false);
                switchTo(member.id);
              }
            }}
            align="start"
            side={isMobile ? "bottom" : "right"}
            sideOffset={4}
          >
            <DropdownMenuGroup>
              <DropdownMenuLabel className="text-sidebar-muted-foreground">
                {t("switchTenant")}
              </DropdownMenuLabel>
              {memberships.map((member, i) => {
                const Logo = logos[i % logos.length] ?? GalleryVerticalEndIcon;
                return (
                  <DropdownMenuItem
                    key={member.id}
                    onClick={() => switchTo(member.id)}
                    className="gap-2 p-2"
                  >
                    <div className="flex size-6 shrink-0 items-center justify-center rounded-md border border-sidebar-border text-sidebar-muted-foreground">
                      <Logo className="size-3.5 shrink-0" aria-hidden="true" />
                    </div>
                    <span className="truncate">{member.alias}</span>
                    {i < 9 && (
                      <DropdownMenuShortcut
                        className="text-sidebar-muted-foreground"
                        aria-hidden="true"
                      >
                        {i + 1}
                      </DropdownMenuShortcut>
                    )}
                  </DropdownMenuItem>
                );
              })}
            </DropdownMenuGroup>
          </DropdownMenuContent>
        </DropdownMenu>
      </SidebarMenuItem>
    </SidebarMenu>
  );
}
