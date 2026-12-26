"use client";

// Adapted from shadcn/ui sidebar-07, MIT.
import { ChevronsUpDownIcon, LogOutIcon } from "lucide-react";
import { useTransition } from "react";
import { Avatar, AvatarFallback } from "../components/avatar";
import {
  DropdownMenu,
  DropdownMenuContent,
  DropdownMenuGroup,
  DropdownMenuItem,
  DropdownMenuLabel,
  DropdownMenuSeparator,
  DropdownMenuTrigger,
} from "../components/dropdown-menu";
import { SidebarMenu, SidebarMenuButton, SidebarMenuItem, useSidebar } from "../components/sidebar";

interface Props {
  name: string;
  email?: string;
  profileLabel: string;
  logoutLabel: string;
  onLogout: () => Promise<void>;
}

function Identity({ name, email }: Pick<Props, "name" | "email">) {
  return (
    <>
      <Avatar className="rounded-lg after:rounded-lg">
        <AvatarFallback className="rounded-lg bg-sidebar-accent text-sidebar-foreground">
          {name.slice(0, 1).toUpperCase()}
        </AvatarFallback>
      </Avatar>
      <div className="grid flex-1 text-left text-sm leading-tight">
        <span className="truncate font-medium">{name}</span>
        {email && name !== email && <span className="truncate text-xs">{email}</span>}
      </div>
    </>
  );
}

export function NavUser({ name, email, profileLabel, logoutLabel, onLogout }: Props) {
  const { isMobile } = useSidebar();
  const [pending, startTransition] = useTransition();
  return (
    <SidebarMenu>
      <SidebarMenuItem>
        <DropdownMenu>
          <DropdownMenuTrigger
            aria-label={profileLabel}
            disabled={pending}
            render={<SidebarMenuButton size="lg" className="aria-expanded:bg-muted" />}
          >
            <Identity name={name} email={email} />
            <ChevronsUpDownIcon className="ml-auto size-4" aria-hidden="true" />
          </DropdownMenuTrigger>
          <DropdownMenuContent
            className="min-w-56"
            side={isMobile ? "top" : "right"}
            align="end"
            sideOffset={4}
          >
            <DropdownMenuGroup>
              <DropdownMenuLabel className="p-0 font-normal">
                <div className="flex items-center gap-2 px-1 py-1.5">
                  <Identity name={name} email={email} />
                </div>
              </DropdownMenuLabel>
            </DropdownMenuGroup>
            <DropdownMenuSeparator />
            <DropdownMenuItem onClick={() => startTransition(onLogout)}>
              <LogOutIcon aria-hidden="true" />
              {logoutLabel}
            </DropdownMenuItem>
          </DropdownMenuContent>
        </DropdownMenu>
      </SidebarMenuItem>
    </SidebarMenu>
  );
}
