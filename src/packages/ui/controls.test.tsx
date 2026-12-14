import { expect, test } from "bun:test";
import { renderToStaticMarkup } from "react-dom/server";
import { Button } from "./button";
import { Card, CardContent, CardTitle } from "./card";
import { Input } from "./input";

test("login controls preserve form attributes and accessible names", () => {
  const html = renderToStaticMarkup(
    <Card>
      <CardTitle>Sign in</CardTitle>
      <CardContent>
        <Input
          aria-label="Password"
          name="password"
          type="password"
          autoComplete="current-password"
          required
        />
        <Button type="submit" disabled>
          Continue
        </Button>
      </CardContent>
    </Card>,
  );
  expect(html).toContain("Sign in");
  expect(html).toContain('aria-label="Password"');
  expect(html).toContain('name="password"');
  expect(html).toContain('type="password"');
  expect(html).toContain('autoComplete="current-password"');
  expect(html).toMatch(/<button[^>]*type="submit"[^>]*disabled/);
});

test("a link styled as a button remains a single anchor", () => {
  const html = renderToStaticMarkup(
    <Button asChild variant="link">
      <a href="/account">Account</a>
    </Button>,
  );
  expect(html).toMatch(/^<a [^>]*href="\/account"[^>]*>Account<\/a>$/);
});
