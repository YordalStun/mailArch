// Opens every cleaned page in a real browser, with scripts ON and the page's own security policy
// removed, so only the cleaning is being tested. Any request beyond the page itself, any dialog,
// and any script that manages to run is a failure. Prints JSON: { pages, failures: [...] }.
const { chromium } = require('playwright');
const fs = require('fs');
const path = require('path');

(async () => {
  const dir = process.argv[2];
  const files = fs.readdirSync(dir).filter(f => f.endsWith('.html')).sort();
  const browser = await chromium.launch();
  const failures = [];
  for (const f of files) {
    const html = fs.readFileSync(path.join(dir, f), 'utf8').replace(/<meta http-equiv="Content-Security-Policy"[^>]*>/i, '');
    const context = await browser.newContext({ javaScriptEnabled: true });
    const page = await context.newPage();
    const problems = [];
    await context.route('**/*', route => {
      const url = route.request().url();
      if (url === 'https://mailarch.test/page') return route.fulfill({ status: 200, contentType: 'text/html', body: html });
      if (url.startsWith('data:')) return route.continue();
      problems.push('request: ' + url);
      return route.abort();
    });
    page.on('dialog', d => { problems.push('dialog: ' + d.message()); d.dismiss().catch(() => {}); });
    page.on('popup', p => problems.push('popup: ' + p.url()));
    page.on('framenavigated', fr => { if (fr !== page.mainFrame()) problems.push('frame: ' + fr.url()); });
    page.on('websocket', ws => problems.push('websocket: ' + ws.url()));
    try {
      await page.goto('https://mailarch.test/page', { waitUntil: 'load', timeout: 15000 });
      // Poke it: hover and focus everything, the way a person reading it would.
      await page.mouse.move(10, 10); await page.mouse.move(300, 200);
      await page.keyboard.press('Tab'); await page.keyboard.press('Tab');
      await page.waitForTimeout(150);
      if (page.url() !== 'https://mailarch.test/page') problems.push('navigated to ' + page.url());
      const scripts = await page.evaluate(() => document.querySelectorAll('script,iframe,object,embed,frame').length);
      if (scripts) problems.push('active elements: ' + scripts);
    } catch (e) { problems.push('error: ' + e.message.split('\n')[0]); }
    if (problems.length) failures.push({ file: f, problems });
    await context.close();
  }
  await browser.close();
  console.log(JSON.stringify({ pages: files.length, failures }));
})().catch(e => { console.log(JSON.stringify({ pages: 0, failures: [{ file: '*', problems: [String(e)] }] })); process.exit(0); });
