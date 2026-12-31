import { afterEach, describe, expect, it } from "bun:test";
import { cleanup, screen } from "@testing-library/react";
import { makeCatalogOffer, TENANT_ID } from "@/server/commerce/fixtures.testing";
import { MESSAGES } from "@/server/commerce/types";
import type { AdminOfferView } from "@/server/commerce/validate";
import { render } from "@/testing/render";
import { OffersView } from "./offers-view";

afterEach(cleanup);

const sharedOffer = makeCatalogOffer({
  offerId: "postgres-shared-monthly",
  productFamilyId: "postgresql",
  tier: "shared",
  displayName: "PostgreSQL shared monthly",
  basePrice: { amountMinor: 1000, currency: "USD" },
  addOns: [],
});

const dedicatedOffer = makeCatalogOffer();

function okResult(offers: AdminOfferView[]) {
  return { kind: "ok" as const, tenantId: TENANT_ID, offers };
}

describe("OffersView", () => {
  it("asks for one tenant and renders no catalog before selection", () => {
    render(<OffersView result={{ kind: "selectTenant" }} tenantInput="" />);

    expect(screen.getByRole("heading", { name: "Offers" })).toBeDefined();
    expect(
      screen.getByText("Select one tenant to review its currently advertised offers."),
    ).toBeDefined();
    const form = document.querySelector("form");
    expect(form?.getAttribute("action")).toBe("/offers");
    expect(form?.getAttribute("method")).toBe("get");
    expect(screen.getByLabelText("Tenant UUID")).toBeDefined();
    expect(screen.queryByRole("article")).toBeNull();
  });

  it("renders read-only families, tiers, prices and eligible add-ons", () => {
    render(<OffersView result={okResult([sharedOffer, dedicatedOffer])} tenantInput={TENANT_ID} />);

    expect(screen.getByRole("heading", { name: `Tenant ${TENANT_ID}` })).toBeDefined();
    expect(screen.getByRole("heading", { name: "PostgreSQL shared monthly" })).toBeDefined();
    expect(screen.getByRole("heading", { name: "PostgreSQL dedicated monthly" })).toBeDefined();
    expect(screen.getByText("postgres-shared-monthly")).toBeDefined();
    expect(screen.getByText("postgres-dedicated-monthly")).toBeDefined();
    expect(screen.getAllByText("PostgreSQL").length).toBeGreaterThanOrEqual(2);
    expect(screen.getByText("Shared")).toBeDefined();
    expect(screen.getByText("Dedicated")).toBeDefined();
    expect(screen.getByText("$10.00")).toBeDefined();
    expect(screen.getByText("$30.00")).toBeDefined();
    expect(screen.getByRole("heading", { name: "Eligible add-ons" })).toBeDefined();
    expect(screen.getByText("Read replica access")).toBeDefined();
    expect(screen.getByText("replicaReadAccess")).toBeDefined();
    expect(screen.getByText("$5.00")).toBeDefined();
    expect(
      screen.getByRole("link", { name: "View this tenant's orders" }).getAttribute("href"),
    ).toBe(`/orders?tenantId=${TENANT_ID}`);
    for (const name of [/publish/i, /unpublish/i, /edit/i, /delete/i, /create/i, /archive/i]) {
      expect(screen.queryByRole("button", { name })).toBeNull();
      expect(screen.queryByRole("link", { name })).toBeNull();
    }
  });

  it("keeps opaque future family keys and add-on codes visible", () => {
    const future = makeCatalogOffer({
      offerId: "opaque-future-offer",
      productFamilyId: "future-product",
      tier: "shared",
      displayName: "Future database",
      basePrice: { amountMinor: 1500, currency: "USD" },
      addOns: [
        {
          code: "future-addon",
          productFamilyId: "future-product",
          displayName: "Future add-on",
          price: { amountMinor: 500, currency: "USD" },
        },
      ],
    });
    render(<OffersView result={okResult([future])} tenantInput={TENANT_ID} />);

    expect(screen.getByRole("heading", { name: "Future database" })).toBeDefined();
    expect(screen.getAllByText("future-product")).toHaveLength(2);
    expect(screen.getByText("future-addon")).toBeDefined();
    expect(screen.getByText("Future add-on")).toBeDefined();
  });

  it("preserves an attempted tenant value when the UUID is invalid", () => {
    render(
      <OffersView
        result={{ kind: "invalidTenant", message: MESSAGES.invalidTenant }}
        tenantInput="not-a-uuid"
      />,
    );

    const input = screen.getByLabelText("Tenant UUID") as HTMLInputElement;
    expect(input.value).toBe("not-a-uuid");
    expect(input.getAttribute("aria-invalid")).toBe("true");
    expect(
      screen.getByText(
        "Enter the tenant UUID exactly as issued by Keycloak (lowercase hexadecimal).",
      ),
    ).toBeDefined();
    expect(document.querySelector("form")?.getAttribute("action")).toBe("/offers");
    expect(screen.queryByRole("article")).toBeNull();
  });

  it("shows expired, forbidden, unavailable and error states without staff secrets", () => {
    render(<OffersView result={{ kind: "unauthorized" }} />);
    expect(screen.getByText(/session has expired/i)).toBeDefined();
    expect(screen.getByRole("link", { name: "Sign in" }).getAttribute("href")).toBe("/sign-in");
    cleanup();

    render(<OffersView result={{ kind: "forbidden" }} />);
    expect(screen.getByText(/do not have permission/i)).toBeDefined();
    cleanup();

    render(<OffersView result={{ kind: "unavailable" }} />);
    expect(screen.getByText(/temporarily unavailable/i)).toBeDefined();
    cleanup();

    render(<OffersView result={{ kind: "error", message: MESSAGES.genericError }} />);
    expect(screen.getByText("We could not load this commerce data.")).toBeDefined();

    const text = document.body.textContent ?? "";
    expect(text).not.toContain("fixture-token");
    expect(text).not.toContain("license");
  });

  it("renders the offers catalog in Danish", () => {
    render(
      <OffersView result={okResult([sharedOffer, dedicatedOffer])} tenantInput={TENANT_ID} />,
      {
        locale: "da",
      },
    );

    expect(screen.getByRole("heading", { name: "Tilbud" })).toBeDefined();
    expect(
      screen.getByRole("link", { name: "Se denne organisations ordrer" }).getAttribute("href"),
    ).toBe(`/orders?tenantId=${TENANT_ID}`);
    expect(screen.getAllByText("Produktfamilie").length).toBeGreaterThan(0);
    expect(screen.getAllByText("Pris").length).toBeGreaterThan(0);
    expect(screen.getByRole("heading", { name: "Mulige tilføjelser" })).toBeDefined();
    expect(screen.getByText("Delt")).toBeDefined();
    expect(screen.getByText("Dedikeret")).toBeDefined();
  });
});
