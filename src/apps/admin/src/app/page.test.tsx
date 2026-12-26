import { afterEach, describe, expect, it } from "bun:test";
import { cleanup, screen } from "@testing-library/react";
import { render } from "@/testing/render";
import AdminHomePage from "./dashboard";

afterEach(cleanup);

describe("Admin home", () => {
  it("points staff to a single-tenant order view without prefetching global data", () => {
    render(<AdminHomePage />);

    expect(screen.getByRole("heading", { name: "Commerce administration" })).toBeDefined();
    expect(screen.queryByRole("combobox")).toBeNull();
    expect(screen.getByRole("link", { name: "View orders" }).getAttribute("href")).toBe("/orders");
    expect(document.body.textContent ?? "").not.toContain("license");
  });
});
