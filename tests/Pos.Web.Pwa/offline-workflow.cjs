const { chromium } = require(process.env.VAULTFLOW_PLAYWRIGHT_PACKAGE || 'playwright');

const origin = process.argv[2] || 'http://localhost:5321';
const deviceId = '3b690355-7f10-45ea-8968-c8491cbb6431';
const locationId = '3344f205-4478-44f5-aa2e-a23e98bb09bf';
const userId = '709c758d-f123-4d5b-a519-6619a11ca797';
const secondUserId = '4905272e-b03c-4269-97f0-7fe35af91aad';
const productId = 'ee4a8c8e-44cc-4c30-bbac-aea229612b2a';
const unitId = '71e7f562-1191-4531-9af4-71397327096c';
const orderId = '62c940fc-99d0-47b5-a32d-3fa3a60dde42';
const milkId = '0b0c3a4e-4a55-4c62-9a51-6f1a35a5c001';
const tinsId = '0b0c3a4e-4a55-4c62-9a51-6f1a35a5c002';
const doneId = '0b0c3a4e-4a55-4c62-9a51-6f1a35a5c003';
const otherOrderId = '0b0c3a4e-4a55-4c62-9a51-6f1a35a5c004';
const permissions = ['purchase.create', 'purchase.view', 'purchase.receive', 'inventory.view'];
// The menu follows the online site: purchase orders belong to the owner.
const roles = ['Owner'];
const snapshot = {
  baseline: { cursor: 1, items: [{ type: 'LocationChanged', key: locationId,
    payload: { locationId, currencyCode: 'PHP' } }] },
  categories: [], units: [], suppliers: [],
  products: [{ id: productId, sku: 'TEST-1', name: 'Test rice', isActive: true,
    baseUnitOfMeasureId: unitId, defaultPurchaseCost: 11, barcodes: ['5901234123457'] }],
  stockLevels: { locationId, name: 'Pilot store', products: [{ productId, sku: 'TEST-1',
    name: 'Test rice', available: 12, inTransit: 2, onHold: 1, status: 'Healthy' }] },
  orders: [{ id: orderId, number: 'PO-PILOT', status: 'Ordered', destinationLocationId: locationId,
    lines: [{ id: productId, productId, productName: 'Test rice', orderedQuantity: 10, receivedQuantity: 4, unitCost: 11,
      tracksBatches: false, tracksExpiry: false },
    { id: milkId, productId: milkId, productName: 'Test milk', orderedQuantity: 6, unitCost: 80,
      tracksBatches: true, tracksExpiry: true },
    { id: tinsId, productId: tinsId, productName: 'Test tins', orderedQuantity: 4, unitCost: 50,
      tracksBatches: false, tracksExpiry: true },
    { id: doneId, productId: doneId, productName: 'Test done', orderedQuantity: 3, receivedQuantity: 3, unitCost: 5 }] },
  { id: otherOrderId, number: 'PO-OTHER', status: 'Ordered', destinationLocationId: locationId,
    lines: [{ id: otherOrderId, productId, productName: 'Other rice', orderedQuantity: 2, unitCost: 11 }] }],
  downloadedAtUtc: new Date().toISOString(),
};
// A realistic catalog-sized encrypted payload must survive storage and unlock;
// a tiny fixture would miss browser argument-limit failures during encoding.
for (let index = 0; index < 800; index++) snapshot.products.push({
  id: `00000000-0000-4000-8000-${String(index).padStart(12, '0')}`,
  sku: `CATALOG-${index}`, name: `Catalog fixture product ${index}`, isActive: true,
  baseUnitOfMeasureId: unitId, defaultPurchaseCost: 11, barcodes: [`FIXTURE-${index}`],
});

// The stock table's Available column, read from the product's own row.
async function expectAvailable(page, quantity) {
  const row = page.locator('#all-products').getByRole('row', { name: /Test rice/ });
  await row.waitFor();
  const shown = (await row.getByRole('cell').nth(1).innerText()).trim();
  if (shown !== quantity) throw new Error(`Available stock shows ${shown}, expected ${quantity}.`);
}

(async () => {
  const browser = await chromium.launch({ headless: true });
  try {
    const context = await browser.newContext();
    await context.addInitScript(({ deviceId, locationId, userId, secondUserId, snapshot, permissions, roles }) => {
      const nativeFetch = window.fetch.bind(window);
      const json = body => new Response(JSON.stringify(body), { status: 200,
        headers: { 'Content-Type': 'application/json' } });
      window.fetch = async (input, options = {}) => {
        const path = new URL(typeof input === 'string' ? input : input.url, location.href).pathname;
        if (!path.startsWith('/offline/api/')) return nativeFetch(input, options);
        if (!navigator.onLine) throw new TypeError('Failed to fetch');
        if (path.endsWith('/enrol')) {
          if (JSON.parse(options.body).osVersion.length > 64)
            return new Response('Device OS version exceeds the server storage limit.', { status: 400 });
          return json({ deviceId, locationId });
        }
        if (path.endsWith('/login')) {
          const signedInId = JSON.parse(options.body).userName === 'pilot2' ? secondUserId : userId;
          localStorage.setItem('pwa-smoke-online-user', signedInId);
          return json({ user: { userId: signedInId, displayName: signedInId === userId ? 'Pilot User' : 'Second User', permissions, roles }, deviceId, locationId });
        }
        if (path.endsWith('/me')) {
          const signedInId = localStorage.getItem('pwa-smoke-online-user') || userId;
          return json({ user: { userId: signedInId, displayName: signedInId === userId ? 'Pilot User' : 'Second User', permissions, roles }, deviceId, locationId });
        }
        if (path.endsWith('/snapshot')) return json(snapshot);
        if (path.endsWith('/pull')) return json({ nextCursor: 1, changes: [], errorCode: null });
        if (path.endsWith('/push')) {
          const events = JSON.parse(options.body).events;
          const uploads = JSON.parse(localStorage.getItem('pwa-smoke-uploads') || '[]');
          uploads.push(...events);
          localStorage.setItem('pwa-smoke-uploads', JSON.stringify(uploads));
          if (uploads.length === 1) throw new TypeError('Uncertain response');
          // The first version of a receiving count is refused, so it has to be corrected.
          return json({ results: events.map(event => ({ eventId: event.eventId,
            ...(event.eventType === 'PwaReceivingCount' && !event.payload.replacesEventId
              ? { outcome: 'Rejected', message: 'Check the count.' } : { outcome: 'Accepted' }) })) });
        }
        return new Response(null, { status: 404 });
      };
    }, { deviceId, locationId, userId, secondUserId, snapshot, permissions, roles });
    const page = await context.newPage();
    const errors = [];
    page.on('pageerror', error => errors.push(error.message));
    await page.goto(`${origin}/offline/`);
    await page.getByRole('heading', { name: 'Welcome back' }).waitFor();
    await page.evaluate(async () => {
      const store = await import('/offline/js/offline-store.js');
      await store.enrol('pilot-code');
      await store.login('pilot', 'correct horse battery staple', '', '');
      await store.download();
      await store.lock();
    });
    await page.evaluate(() => navigator.serviceWorker.ready);
    await context.setOffline(true);
    await page.goto(`${origin}/login`);
    await context.setOffline(false);
    await page.getByText('Opening saved data').waitFor({ state: 'hidden' });
    await page.getByLabel('Username or email').fill('pilot');
    await page.getByLabel('Password', { exact: true }).fill('correct horse battery staple');
    await page.getByRole('button', { name: 'Open workspace' }).click();
    await page.getByRole('heading', { name: /^Good (morning|afternoon|evening), Pilot$/ }).waitFor();
    await page.getByRole('navigation', { name: 'Primary navigation' }).getByRole('link', { name: 'Purchase orders' }).click();
    await page.getByRole('heading', { name: 'Purchase orders' }).waitFor();
    await page.getByRole('button', { name: /New purchase order/ }).click();
    await page.getByLabel('Supplier name').fill('Pilot Supplier');
    await page.getByLabel('Search catalog').fill('rice');
    await page.getByRole('button', { name: 'Add', exact: true }).click();
    await page.getByRole('button', { name: 'Queue purchase draft' }).click();
    await page.getByText('Saved on device', { exact: true }).first().waitFor();
    await page.evaluate(() => navigator.serviceWorker.ready);
    const cachedScanner = await page.evaluate(async () => {
      const key = (await caches.keys()).find(name => name.startsWith('vaultflow-root-shell-'));
      return Boolean(key && await (await caches.open(key)).match('/offline/lib/zxing-wasm/zxing_reader.wasm'));
    });
    if (!cachedScanner) throw new Error('Scanner WASM was not cached.');
    await context.setOffline(true);
    await page.reload();
    await page.getByRole('heading', { name: 'Welcome back' }).waitFor();
    await page.getByText('Opening saved data').waitFor({ state: 'hidden' });
    await page.getByLabel('Username or email').fill('pilot');
    await page.getByLabel('Password', { exact: true }).fill('correct horse battery staple');
    await page.getByRole('button', { name: 'Open workspace' }).click();
    // A menu section folds, the choice is kept on the device, and it opens again.
    const menu = page.getByRole('navigation', { name: 'Primary navigation' });
    const inventorySection = menu.getByRole('button', { name: 'Inventory' });
    await inventorySection.click();
    await menu.getByRole('link', { name: 'Stock levels' }).waitFor({ state: 'detached' });
    if (await inventorySection.getAttribute('aria-expanded') !== 'false') throw new Error('The folded menu section still reads as open.');
    if (await page.evaluate(() => localStorage.getItem('vaultflow.menu.sections')) !== 'Inventory=0') throw new Error('The folded menu section was not remembered.');
    await inventorySection.click();
    await page.getByRole('navigation', { name: 'Primary navigation' }).getByRole('link', { name: 'Stock levels' }).click();
    await expectAvailable(page, '12');
    await page.getByRole('navigation', { name: 'Primary navigation' }).getByRole('link', { name: /Pending work/ }).click();
    await page.getByText('Saved on device', { exact: true }).first().waitFor();
    await context.setOffline(false);
    await page.getByRole('button', { name: 'Sync pending work' }).click();
    await page.getByText('Confirmed', { exact: true }).waitFor();
    const uploads = await page.evaluate(() => JSON.parse(localStorage.getItem('pwa-smoke-uploads') || '[]'));
    if (uploads.length !== 2 || uploads[0].eventId !== uploads[1].eventId ||
      uploads[0].deviceSequence !== uploads[1].deviceSequence)
      throw new Error(`Retry identity changed: ${JSON.stringify(uploads)}`);
    await page.getByRole('button', { name: 'Lock workspace' }).click();
    await page.evaluate(async () => {
      const store = await import('/offline/js/offline-store.js');
      await store.login('pilot2', 'correct horse battery staple', '', '');
      await store.download();
      await store.lock();
    });
    await context.setOffline(true);
    await page.goto(`${origin}/login`);
    await context.setOffline(false);
    await page.getByText('Opening saved data').waitFor({ state: 'hidden' });
    await page.getByLabel('Username or email').fill('pilot2');
    await page.getByLabel('Password', { exact: true }).fill('correct horse battery staple');
    await page.getByRole('button', { name: 'Open workspace' }).click();
    await page.getByRole('navigation', { name: 'Primary navigation' }).getByRole('link', { name: /Pending work/ }).click();
    await page.getByText('No work saved on this device yet.').waitFor();
    await page.getByRole('button', { name: 'Lock workspace' }).click();
    await page.getByLabel('Username or email').fill('pilot');
    await page.getByLabel('Password', { exact: true }).fill('correct horse battery staple');
    await page.getByRole('button', { name: 'Open workspace' }).click();
    await page.getByRole('navigation', { name: 'Primary navigation' }).getByRole('link', { name: /Pending work/ }).click();
    await page.getByText('Confirmed', { exact: true }).waitFor();
    await context.setOffline(true);
    const secondTab = await context.newPage();
    await secondTab.goto(`${origin}/login`);
    await secondTab.getByRole('heading', { name: 'Welcome back' }).waitFor();
    await secondTab.getByText('Opening saved data').waitFor({ state: 'hidden' });
    await secondTab.getByLabel('Username or email').fill('pilot');
    await secondTab.getByLabel('Password', { exact: true }).fill('correct horse battery staple');
    await secondTab.getByRole('button', { name: 'Open workspace' }).click();
    const queueInTab = async (tab, supplier) => {
      await tab.getByRole('navigation', { name: 'Primary navigation' }).getByRole('link', { name: 'Purchase orders' }).click();
      await tab.getByRole('heading', { name: 'Purchase orders' }).waitFor();
      const newOrder = tab.getByRole('button', { name: /New purchase order/ });
      if (await newOrder.isVisible()) await newOrder.click();
      else await tab.getByRole('heading', { name: 'New purchase order' }).waitFor();
      await tab.getByLabel('Supplier name').fill(supplier);
      await tab.getByLabel('Search catalog').fill('rice');
      await tab.getByRole('button', { name: 'Add', exact: true }).click();
      await tab.getByRole('button', { name: 'Queue purchase draft' }).click();
      await tab.getByText('Saved on device', { exact: true }).first().waitFor();
    };
    await Promise.all([queueInTab(page, 'First tab supplier'), queueInTab(secondTab, 'Second tab supplier')]);
    const sequences = await page.evaluate(async () => {
      const opened = indexedDB.open('vaultflow-pwa-v1');
      const db = await new Promise((resolve, reject) => {
        opened.onsuccess = () => resolve(opened.result);
        opened.onerror = () => reject(opened.error);
      });
      const request = db.transaction('outbox').objectStore('outbox').getAll();
      return new Promise((resolve, reject) => {
        request.onsuccess = () => resolve(request.result.map(item => item.sequence));
        request.onerror = () => reject(request.error);
      });
    });
    if (sequences.length !== 3 || new Set(sequences).size !== 3)
      throw new Error(`Two tabs did not allocate distinct sequences: ${sequences}`);
    await page.getByRole('navigation', { name: 'Primary navigation' }).getByRole('link', { name: 'Goods receiving' }).click();
    const orderRow = number => page.locator('.receiving-row', { hasText: number });
    const allDeliveries = page.getByRole('button', { name: 'All deliveries' });
    await orderRow('PO-PILOT').click();
    await page.getByLabel('Barcode', { exact: true }).fill('5901234123457');
    await page.getByRole('button', { name: 'Count one', exact: true }).click();
    await page.getByLabel('Barcode', { exact: true }).fill('UNKNOWN-QUARANTINE');
    await page.getByRole('button', { name: 'Count one', exact: true }).click();
    await page.getByLabel('Description', { exact: true }).fill('Unexpected box');
    await page.getByRole('button', { name: 'Save count on device' }).click();
    await page.getByText('Physical count saved on device.', { exact: true }).waitFor();
    await page.reload();
    await page.getByText('Opening saved data').waitFor({ state: 'hidden' });
    await page.getByLabel('Username or email').fill('pilot');
    await page.getByLabel('Password', { exact: true }).fill('correct horse battery staple');
    await page.getByRole('button', { name: 'Open workspace' }).click();
    await page.getByRole('navigation', { name: 'Primary navigation' }).getByRole('link', { name: 'Goods receiving' }).click();
    if (await page.getByLabel('Arrived quantity for Test rice', { exact: true }).inputValue() !== '1')
      throw new Error('Receiving quantity did not survive an offline reload.');
    if (await page.getByLabel('Description', { exact: true }).inputValue() !== 'Unexpected box')
      throw new Error('Quarantine detail did not survive an offline reload.');
    // What already arrived is not due again, and a finished product is not listed.
    await page.getByRole('button', { name: 'Receive all 6', exact: true }).first().waitFor();
    if (await page.getByRole('article', { name: 'Test done' }).count())
      throw new Error('A product that fully arrived is still listed.');
    // Opening the same order again, or another one and back, keeps the count.
    await allDeliveries.click();
    await orderRow('PO-PILOT').click();
    await allDeliveries.click();
    // However far down the list an order is, its count opens at the top.
    const desktop = page.viewportSize();
    await page.setViewportSize({ width: 390, height: 420 });
    await page.evaluate(() => window.scrollTo(0, document.documentElement.scrollHeight));
    if (!await page.evaluate(() => window.scrollY)) throw new Error('The list was too short to check scrolling.');
    await orderRow('PO-OTHER').click();
    await page.getByLabel('Arrived quantity for Other rice', { exact: true }).waitFor();
    await page.waitForFunction(() => window.scrollY === 0);
    await page.setViewportSize(desktop);
    await allDeliveries.click();
    if (!/Count started/.test(await orderRow('PO-PILOT').innerText()))
      throw new Error('The order does not show that a count was started.');
    await orderRow('PO-PILOT').click();
    await page.getByLabel('Arrived quantity for Test rice', { exact: true }).waitFor();
    if (await page.getByLabel('Arrived quantity for Test rice', { exact: true }).inputValue() !== '1')
      throw new Error('Switching orders lost the count.');
    // A product that expires asks for its date and lot once counted; others never do.
    const queueCount = page.getByRole('button', { name: 'Queue receiving count' });
    const expiry = page.getByLabel('Expiry date for Test milk', { exact: true });
    if (await page.getByLabel(/^(Expiry date|Lot number) for /).count())
      throw new Error('A date or lot was asked for before a product that needs one was counted.');
    await page.getByRole('button', { name: 'One more Test milk', exact: true }).click();
    await expiry.waitFor();
    await queueCount.click();
    await page.getByRole('alert').getByText('Test milk: Enter the expiry date.').waitFor();
    await expiry.fill('2020-01-01');
    await expiry.blur();
    await page.getByText('Test milk: This date has passed.').first().waitFor();
    await expiry.fill('2099-06-01');
    await expiry.blur();
    await page.getByLabel('Lot number for Test milk', { exact: true }).fill('MILK-7');
    await page.getByLabel('Lot number for Test milk', { exact: true }).blur();
    await page.getByText('Test milk: Enter the lot number.').first().waitFor({ state: 'hidden' });
    await queueCount.click();
    await page.getByText('Count saved on device. Stock remains pending server confirmation.', { exact: true }).waitFor();
    await page.getByRole('navigation', { name: 'Primary navigation' }).getByRole('link', { name: 'Stock levels' }).click();
    await expectAvailable(page, '12');
    // The server refuses a dated product sent without a date, even at zero, so
    // the tins that did not come must not be in what is sent.
    await context.setOffline(false);
    const sent = await page.waitForFunction(() => JSON.parse(localStorage.getItem('pwa-smoke-uploads') || '[]')
      .find(item => item.eventType === 'PwaReceivingCount')).then(handle => handle.jsonValue());
    const { lines } = sent.payload;
    if (lines.length !== 2 || lines[0].purchaseOrderLineId !== productId || lines[0].expiresOn || lines[0].lotNumber ||
      lines[1].purchaseOrderLineId !== milkId || lines[1].expiresOn !== '2099-06-01' || lines[1].lotNumber !== 'MILK-7')
      throw new Error(`Receiving count was sent wrongly: ${JSON.stringify(lines)}`);
    // A refused count opens again as it was entered and replaces the first one.
    await page.getByRole('navigation', { name: 'Primary navigation' }).getByRole('link', { name: /Pending work/ }).click();
    await page.getByRole('button', { name: 'Correct this count' }).click();
    if (await expiry.inputValue() !== '2099-06-01' ||
      await page.getByLabel('Description', { exact: true }).inputValue() !== 'Unexpected box')
      throw new Error('The refused count did not come back as it was entered.');
    await page.getByRole('button', { name: 'One more Test tins', exact: true }).waitFor();
    await page.getByRole('button', { name: 'One more Test milk', exact: true }).click();
    await queueCount.click();
    await page.getByText('Replaced', { exact: true }).waitFor();
    await page.getByRole('button', { name: 'Sync pending work' }).click();
    const corrected = await page.waitForFunction(() => JSON.parse(localStorage.getItem('pwa-smoke-uploads') || '[]')
      .find(item => item.payload.replacesEventId)).then(handle => handle.jsonValue());
    if (corrected.payload.replacesEventId !== sent.eventId || corrected.payload.lines[1].quantityReceived !== 2)
      throw new Error(`The corrected count was sent wrongly: ${JSON.stringify(corrected.payload)}`);
    await page.getByRole('button', { name: 'Correct this count' }).waitFor({ state: 'detached' });
    if (errors.length) throw new Error(errors.join('; '));
    console.log('Published PWA workflow passed: offline unlock, inventory, draft, receiving/quarantine reload, expiry and lot, saved counts per order, correcting a refused count, idempotent retry, employee separation and two tabs.');
  } finally { await browser.close(); }
})().catch(error => { console.error(error); process.exitCode = 1; });
