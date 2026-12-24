import assert from "node:assert/strict";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import { test } from "node:test";
import { plan as planGeneration } from "./generate-service.mjs";

function fixture(t) {
  const root = fs.mkdtempSync(path.join(os.tmpdir(), "teck-plan-"));
  t.after(() => fs.rmSync(root, { recursive: true, force: true }));
  for (const layer of ["Application", "Host"]) {
    const project = `Orders.${layer}`;
    const dir = path.join(root, "src/services/commerce/orders", project);
    fs.mkdirSync(dir, { recursive: true });
    fs.writeFileSync(path.join(dir, `${project}.csproj`), "<Project />");
  }
  return (args) => planGeneration(args, root);
}

test("service names select a bounded domain and project directory", (t) => {
  const plan = fixture(t);
  const request = plan(["service", "--name", "Inventory", "--domain", "commerce"]);
  assert.equal(request.directory, "src/services/commerce/inventory");
  assert.throws(
    () => plan(["service", "--name", "Orders", "--domain", "warehouse"]),
    /already exists/,
  );
  for (const name of ["../Orders", "orders", "A.B", "A/B", "A\\B", "A;B", "CON", ""]) {
    assert.throws(() => plan(["service", "--name", name, "--domain", "commerce"]));
  }
  for (const domain of ["../src", "gateway", "Mixed.Name"]) {
    assert.throws(() => plan(["service", "--name", "Inventory", "--domain", domain]));
  }
});

test("slice generation resolves the actual owner and rejects unsafe parameters", (t) => {
  const plan = fixture(t);
  const args = [
    "endpoint",
    "--name",
    "CreateProduct",
    "--service",
    "Orders",
    "--capability",
    "Catalog",
    "--model",
    "Teck.Cloud.Commerce.Orders.Domain.Aggregates.Orders.Order",
    "--method",
    "POST",
  ];
  assert.equal(plan(args).directory, "src/services/commerce/orders");
  for (const extra of [
    ["--force"],
    ["--version", "0"],
    ["--scope", 'x"'],
    ["--domain", "wrong"],
    ["--name", "Other"],
  ]) {
    assert.throws(() => plan([...args, ...extra]));
  }
  assert.throws(() => plan([...args.slice(0, -1), "TRACE"]));
});
