"use client";

// Adapted from shadcn/ui sidebar-07, MIT.
import {
  ChevronRightIcon,
  DatabaseIcon,
  LayoutDashboardIcon,
  ReceiptTextIcon,
  ShoppingBagIcon,
  StoreIcon,
} from "lucide-react";
import type { ReactElement } from "react";
import {
  Breadcrumb,
  BreadcrumbItem,
  BreadcrumbLink,
  BreadcrumbList,
  BreadcrumbPage,
  BreadcrumbSeparator,
} from "../components/breadcrumb";
import { Collapsible, CollapsibleContent, CollapsibleTrigger } from "../components/collapsible";
import {
  SidebarGroup,
  SidebarGroupLabel,
  SidebarMenu,
  SidebarMenuButton,
  SidebarMenuItem,
  SidebarMenuSub,
  SidebarMenuSubButton,
  SidebarMenuSubItem,
  useSidebar,
} from "../components/sidebar";

const icons = {
  catalog: DatabaseIcon,
  basket: ShoppingBagIcon,
  dashboard: LayoutDashboardIcon,
  orders: ReceiptTextIcon,
};
interface NavigationItem {
  icon: keyof typeof icons;
  label: string;
  link: ReactElement;
  active: boolean;
}

interface MenuProps {
  label: string;
  section: string;
  items: NavigationItem[];
  group?: { title: string; items: NavigationItem[] };
}

export function ApplicationMenu({ label, section, items, group }: MenuProps) {
  const { setOpenMobile, state, isMobile } = useSidebar();
  const iconsOnly = state === "collapsed" && !isMobile;
  const links = iconsOnly && group ? [...group.items, ...items] : items;
  return (
    <nav aria-label={label}>
      <SidebarGroup>
        <SidebarGroupLabel>{section}</SidebarGroupLabel>
        <SidebarMenu>
          {group && !iconsOnly && (
            <Collapsible defaultOpen className="group/collapsible" render={<SidebarMenuItem />}>
              <CollapsibleTrigger render={<SidebarMenuButton />}>
                <StoreIcon aria-hidden="true" />
                <span>{group.title}</span>
                <ChevronRightIcon
                  aria-hidden="true"
                  className="ml-auto transition-transform duration-200 group-data-open/collapsible:rotate-90"
                />
              </CollapsibleTrigger>
              <CollapsibleContent>
                <SidebarMenuSub>
                  {group.items.map(({ label, link, icon, active }) => (
                    <SidebarMenuSubItem key={icon}>
                      <SidebarMenuSubButton
                        render={link}
                        isActive={active}
                        aria-current={active ? "page" : undefined}
                        onClick={() => setOpenMobile(false)}
                      >
                        <span>{label}</span>
                      </SidebarMenuSubButton>
                    </SidebarMenuSubItem>
                  ))}
                </SidebarMenuSub>
              </CollapsibleContent>
            </Collapsible>
          )}
          {links.map(({ label, link, icon, active }) => {
            const Icon = icons[icon];
            return (
              <SidebarMenuItem key={icon}>
                <SidebarMenuButton
                  render={link}
                  tooltip={label}
                  aria-label={label}
                  isActive={active}
                  aria-current={active ? "page" : undefined}
                  onClick={() => setOpenMobile(false)}
                >
                  <Icon aria-hidden="true" />
                  <span>{label}</span>
                </SidebarMenuButton>
              </SidebarMenuItem>
            );
          })}
        </SidebarMenu>
      </SidebarGroup>
    </nav>
  );
}

export function ApplicationBreadcrumb({
  label,
  app,
  page,
  parent,
}: {
  label: string;
  app: string;
  page: string;
  parent?: ReactElement;
}) {
  return (
    <Breadcrumb aria-label={label}>
      <BreadcrumbList className="text-sidebar-muted-foreground">
        <BreadcrumbItem>
          <BreadcrumbLink href="/">{app}</BreadcrumbLink>
        </BreadcrumbItem>
        <BreadcrumbSeparator />
        {parent && (
          <>
            <BreadcrumbItem>
              <BreadcrumbLink render={parent} />
            </BreadcrumbItem>
            <BreadcrumbSeparator />
          </>
        )}
        <BreadcrumbItem>
          <BreadcrumbPage className="text-sidebar-foreground">{page}</BreadcrumbPage>
        </BreadcrumbItem>
      </BreadcrumbList>
    </Breadcrumb>
  );
}
