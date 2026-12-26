import { GalleryVerticalEndIcon } from "lucide-react";
// Adapted from shadcn/ui sidebar-07, MIT.
import type { ReactNode } from "react";
import { Separator } from "../components/separator";
import {
  Sidebar,
  SidebarContent,
  SidebarFooter,
  SidebarHeader,
  SidebarMenu,
  SidebarMenuButton,
  SidebarMenuItem,
  SidebarRail,
} from "../components/sidebar";
import type { SharedMessages } from "../lib/preferences";
import { NavUser } from "./nav-user";

interface SidebarProps {
  labels: SharedMessages;
  profile: { name?: string; email?: string };
  app: string;
  tenant?: ReactNode;
  search?: ReactNode;
  children: ReactNode;
  onLogout: () => Promise<void>;
}

export function ApplicationSidebar({
  app,
  tenant,
  search,
  profile,
  children,
  onLogout,
  labels,
}: SidebarProps) {
  return (
    <Sidebar mobileTitle={app} closeLabel={labels.closeMenu} collapsible="icon">
      <aside aria-label={app} className="flex min-h-0 flex-1 flex-col">
        <SidebarHeader>
          {tenant || (
            <SidebarMenu>
              <SidebarMenuItem>
                <SidebarMenuButton size="lg" render={<a href="/" aria-label={`Teck ${app}`} />}>
                  <span
                    aria-hidden="true"
                    className="flex aspect-square size-8 shrink-0 items-center justify-center rounded-lg bg-sidebar-primary text-sidebar-primary-foreground"
                  >
                    <GalleryVerticalEndIcon className="size-4" />
                  </span>
                  <div className="grid flex-1 text-left text-sm leading-tight">
                    <span className="truncate font-medium">Teck</span>
                    <span className="truncate text-xs">{app}</span>
                  </div>
                </SidebarMenuButton>
              </SidebarMenuItem>
            </SidebarMenu>
          )}
          {search}
        </SidebarHeader>
        <SidebarContent>{children}</SidebarContent>
        <SidebarFooter>
          <Separator className="bg-sidebar-border" />
          <section aria-label={labels.profile}>
            <NavUser
              name={profile.name || profile.email || labels.account}
              email={profile.email}
              profileLabel={labels.profile}
              logoutLabel={labels.logout}
              onLogout={onLogout}
            />
          </section>
        </SidebarFooter>
      </aside>
      <SidebarRail title={labels.resizeMenu} />
    </Sidebar>
  );
}
