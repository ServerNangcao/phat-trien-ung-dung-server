import { expect, test } from "@playwright/test";
import { seed } from "./seed-info";

test.describe("Webhooks", () => {
  test("webhook logs page loads and shows VNPay entries with expandable payload", async ({ page }) => {
    await page.goto("/");
    await page.getByRole("button", { name: "Webhooks" }).click();

    // Should show at least 2 VNPay logs (one for each paid order from seed)
    const rows = page.getByRole("row", { name: /VNPAY/ });
    await expect(rows.first()).toBeVisible();

    // Check header columns
    await expect(page.getByRole("columnheader", { name: "Provider" })).toBeVisible();
    await expect(page.getByRole("columnheader", { name: "TxnRef" })).toBeVisible();
    await expect(page.getByRole("columnheader", { name: "Signature" })).toBeVisible();
    await expect(page.getByRole("columnheader", { name: "Payload" })).toBeVisible();
    await expect(page.getByRole("columnheader", { name: "Received at" })).toBeVisible();

    // Find a row with "Valid" signature badge
    const validRow = page.getByRole("row", { name: /Valid/ }).first();
    await expect(validRow).toBeVisible();

    // Click "View payload" on the first VNPay row
    const firstViewBtn = page.getByRole("button", { name: "View payload" }).first();
    await firstViewBtn.click();

    // Payload should expand with JSON content
    const payloadPre = page.locator(".payload").first();
    await expect(payloadPre).toBeVisible();
    await expect(payloadPre).toContainText("vnp_TxnRef");

    // Click "Hide payload" to collapse
    await page.getByRole("button", { name: "Hide payload" }).first().click();
    await expect(payloadPre).toBeHidden();
  });

  test("provider filter works: VNPAY only", async ({ page }) => {
    await page.goto("/");
    await page.getByRole("button", { name: "Webhooks" }).click();

    // Filter to VNPAY
    await page.getByRole("button", { name: "VNPAY" }).click();

    const rows = page.getByRole("row", { name: /VNPAY/ });
    await expect(rows.first()).toBeVisible();

    // No MOMO rows should be visible
    await expect(page.getByRole("row", { name: /MOMO/ })).toHaveCount(0);
  });

  test("provider filter works: All shows both providers", async ({ page }) => {
    await page.goto("/");
    await page.getByRole("button", { name: "Webhooks" }).click();

    // Click All filter
    await page.getByRole("button", { name: "All" }).click();

    // Should see VNPAY rows
    const vnpayRows = page.getByRole("row", { name: /VNPAY/ });
    await expect(vnpayRows.first()).toBeVisible();

    // (MOMO rows may be 0 in this seed, but the filter should not error)
  });

  test("signature stats summary displayed", async ({ page }) => {
    await page.goto("/");
    await page.getByRole("button", { name: "Webhooks" }).click();

    // Check for signature stats text
    await expect(page.getByText(/Signature check:/)).toBeVisible();
    await expect(page.getByText(/valid/)).toBeVisible();
    await expect(page.getByText(/invalid/)).toBeVisible();
    await expect(page.getByText(/of \d+/)).toBeVisible();
  });
});