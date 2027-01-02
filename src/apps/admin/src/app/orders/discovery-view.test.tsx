import { afterEach, describe, expect, it } from "bun:test";
import { cleanup, screen } from "@testing-library/react";
import { render } from "@/testing/render";
import { DiscoveryView } from "./discovery-view";

afterEach(cleanup);

const NORTH = "a1b2c3d4-e5f6-4a7b-8c9d-0e1f2a3b4c5d";
const SOUTH = "b2c3d4e5-f6a7-4b8c-9d0e-1f2a3b4c5d6e";
const ORDER = "c3d4e5f6-a7b8-4c9d-8e0f-2a3b4c5d6e7f";

describe("DiscoveryView", () => {
  it("offers labeled organization name search, exact order lookup and the work queue", () => {
    render(<DiscoveryView />);

    expect(screen.getByRole("heading", { name: "Orders" })).toBeDefined();
    expect(screen.getByLabelText("Organization name").getAttribute("required")).not.toBeNull();
    expect(screen.getByLabelText("Exact order ID").getAttribute("required")).not.toBeNull();
    expect(screen.getByRole("button", { name: "Search organizations" })).toBeDefined();
    expect(screen.getByRole("button", { name: "Find order organization" })).toBeDefined();
    expect(screen.getByRole("link", { name: "Open work queue" }).getAttribute("href")).toBe(
      "/orders/queue",
    );
    const forms = [...document.querySelectorAll("form")];
    expect(forms).toHaveLength(2);
    expect(forms.map((form) => form.getAttribute("action"))).toEqual(["/orders", "/orders"]);
    expect(forms.map((form) => form.getAttribute("method"))).toEqual(["get", "get"]);
  });

  it("links distinct mixed-case search results to their intended workspace UUIDs", () => {
    render(
      <DiscoveryView
        search={{
          kind: "ok",
          items: [
            { tenantId: NORTH, displayName: "Example North" },
            { tenantId: SOUTH, displayName: "Example South" },
          ],
          nextCursor: "opaque+/=",
          cursor: "previous+/=",
          scope: "fixture-scope",
          query: "eXaMpLe",
          baseHref: "/orders?name=eXaMpLe",
        }}
      />,
    );

    const links = screen.getAllByRole("link", { name: "Open workspace" });
    const searchHref = `/orders?name=eXaMpLe&cursor=${encodeURIComponent("previous+/=")}`;
    expect(links).toHaveLength(2);
    expect(links[0]?.getAttribute("href")).toBe(
      `/orders/${NORTH}?return=${encodeURIComponent(searchHref)}`,
    );
    expect(links[1]?.getAttribute("href")).toBe(
      `/orders/${SOUTH}?return=${encodeURIComponent(searchHref)}`,
    );
    expect(screen.getByText("Example North")).toBeDefined();
    expect(screen.getByText("Example South")).toBeDefined();
    expect(
      screen
        .getByRole("link", { name: /next/i })
        .getAttribute("href")
        ?.endsWith("cursor=opaque%2B%2F%3D"),
    ).toBe(true);
  });

  it("shows empty, invalid, rejected-cursor and denied search states without rows", () => {
    render(
      <DiscoveryView
        search={{
          kind: "ok",
          items: [],
          nextCursor: null,
          cursor: null,
          scope: "fixture-scope",
          query: "Missing",
          baseHref: "/orders?name=Missing",
        }}
      />,
    );
    expect(screen.getByText("No authorized organizations match this name.")).toBeDefined();
    cleanup();

    render(
      <DiscoveryView
        search={{ kind: "invalid", message: "invalidOrganizationName" }}
        searchInput="a"
      />,
    );
    expect(screen.getByRole("alert").textContent).toContain("between 2 and 100 characters");
    expect((screen.getByLabelText("Organization name") as HTMLInputElement).value).toBe("a");
    cleanup();

    render(
      <DiscoveryView
        search={{
          kind: "cursorRejected",
          message: "cursorExpired",
          firstPageHref: "/orders?name=Commerce",
        }}
        searchInput="Commerce"
      />,
    );
    expect(screen.getByText(/no longer valid/i)).toBeDefined();
    expect(screen.getByRole("link", { name: "First page" }).getAttribute("href")).toBe(
      "/orders?name=Commerce",
    );
    cleanup();

    render(<DiscoveryView search={{ kind: "forbidden" }} />);
    expect(screen.getByText(/do not have permission/i)).toBeDefined();
  });

  it("opens the owning organization and exact order detail from lookup", () => {
    render(
      <DiscoveryView
        lookup={{
          kind: "ok",
          organization: { tenantId: NORTH, displayName: "Example North" },
        }}
        lookupInput={ORDER}
      />,
    );

    const lookupHref = `/orders?orderId=${ORDER}`;
    expect(screen.getByText("Example North")).toBeDefined();
    expect(screen.getByRole("link", { name: "Open workspace" }).getAttribute("href")).toBe(
      `/orders/${NORTH}?return=${encodeURIComponent(lookupHref)}`,
    );
    expect(screen.getByRole("link", { name: "Open order detail" }).getAttribute("href")).toBe(
      `/orders/${NORTH}/${ORDER}?return=${encodeURIComponent(lookupHref)}`,
    );
    expect(screen.queryByRole("button", { name: /approve|reject/i })).toBeNull();
  });

  it("uses the same sanitized not-found notice for lookup no-match", () => {
    render(<DiscoveryView lookup={{ kind: "notFound" }} lookupInput={ORDER} />);

    expect(screen.getByText("No order is available to you with that ID.")).toBeDefined();
    expect(document.body.textContent ?? "").not.toContain(ORDER);
    expect(screen.queryByRole("link", { name: "Open workspace" })).toBeNull();
  });
});
