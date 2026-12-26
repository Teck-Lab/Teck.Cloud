// Adapted from shadcn/ui sidebar-07, MIT.
import type { ReactNode } from "react";
import { Separator } from "../components/separator";
import { SidebarInset, SidebarProvider, SidebarTrigger } from "../components/sidebar";
import { TooltipProvider } from "../components/tooltip";

interface FrameProps {
  app: string;
  menuLabel: string;
  sidebar: ReactNode;
  breadcrumb: ReactNode;
  defaultOpen: boolean;
  preferences: ReactNode;
  basket?: ReactNode;
  children: ReactNode;
}

export function ApplicationFrame({
  app,
  menuLabel,
  defaultOpen,
  sidebar,
  breadcrumb,
  preferences,
  basket,
  children,
}: FrameProps) {
  if (!sidebar)
    return (
      <>
        <header className="flex h-16 items-center gap-2 border-b bg-card px-4 sm:px-6">
          <a
            href="/"
            className="mr-auto flex items-center gap-2.5 font-semibold tracking-tight sm:text-lg"
          >
            <span
              aria-hidden="true"
              className="size-7 rounded-lg bg-linear-135 from-blue-600 from-50% to-sky-400 to-50%"
            />
            Teck {app}
          </a>
          {preferences}
        </header>
        <main className="mx-auto w-full max-w-6xl px-4 py-8 sm:px-6" id="main-content">
          {children}
        </main>
      </>
    );
  return (
    <TooltipProvider>
      <SidebarProvider defaultOpen={defaultOpen}>
        {sidebar}
        <SidebarInset id="main-content" className="min-w-0">
          <header className="sticky top-0 z-30 flex h-16 shrink-0 items-center gap-2 bg-background px-4 transition-[width,height] ease-linear group-has-data-[collapsible=icon]/sidebar-wrapper:h-12">
            <SidebarTrigger aria-label={menuLabel} className="-ml-1" />
            <Separator
              orientation="vertical"
              className="mr-2 data-[orientation=vertical]:h-4 data-[orientation=vertical]:self-center bg-sidebar-border"
            />
            <div className="hidden sm:block">{breadcrumb}</div>
            <div className="ml-auto flex shrink-0 items-center gap-2 sm:gap-4">
              {preferences}
              {basket && <div className="border-l pl-2 sm:pl-4">{basket}</div>}
            </div>
          </header>
          <div className="flex-1 p-4 pt-0">{children}</div>
        </SidebarInset>
      </SidebarProvider>
    </TooltipProvider>
  );
}
