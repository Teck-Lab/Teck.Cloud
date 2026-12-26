export function localeFor(value?: string) {
  return value === "da" ? "da" : "en";
}

export function themeFor(value?: string) {
  return value === "dark" ? "dark" : "light";
}

export const sharedMessages = {
  en: {
    menu: "Toggle navigation",
    closeMenu: "Close navigation",
    resizeMenu: "Toggle sidebar",
    breadcrumbs: "Breadcrumbs",
    platform: "Platform",
    language: "Language",
    light: "Switch to light mode",
    dark: "Switch to dark mode",
    profile: "Profile",
    account: "My account",
    logout: "Log out",
    table: {
      orders: "Orders",
      order: "Order",
      tier: "Tier",
      status: "Status",
      total: "Total",
      empty: "No orders found.",
    },
    pagination: { label: "Pagination", first: "First page", previous: "Previous", next: "Next" },
    statuses: {
      pendingPayment: "Payment pending",
      pendingApproval: "Approval pending",
      pendingReadiness: "Readiness pending",
      active: "Active",
      rejected: "Rejected",
      failed: "Failed",
      unknown: "Unknown",
    },
  },
  da: {
    menu: "Vis eller skjul menu",
    closeMenu: "Luk menu",
    resizeMenu: "Skift sidepanelets bredde",
    breadcrumbs: "Brødkrummer",
    platform: "Platform",
    language: "Sprog",
    light: "Skift til lyst tema",
    dark: "Skift til mørkt tema",
    profile: "Profil",
    account: "Min konto",
    logout: "Log ud",
    table: {
      orders: "Ordrer",
      order: "Ordre",
      tier: "Plantype",
      status: "Status",
      total: "I alt",
      empty: "Ingen ordrer fundet.",
    },
    pagination: {
      label: "Sideinddeling",
      first: "Første side",
      previous: "Forrige",
      next: "Næste",
    },
    statuses: {
      pendingPayment: "Afventer betaling",
      pendingApproval: "Afventer godkendelse",
      pendingReadiness: "Afventer klargøring",
      active: "Aktiv",
      rejected: "Afvist",
      failed: "Mislykket",
      unknown: "Ukendt",
    },
  },
};
export type SharedMessages = typeof sharedMessages.en;
