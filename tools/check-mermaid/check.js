// Renders every ```mermaid block of a Markdown file with the pinned, locally installed
// Mermaid and fails if any block does not render cleanly.
//
//   cd tools/check-mermaid && npm ci
//   node tools/check-mermaid/check.js docs/flux-aplicatie.md [output.png]
//
// Uses the Playwright + Chromium that are pre-installed in the cloud environment.
const { chromium } = require('playwright');
const fs = require('fs');
const path = require('path');

(async () => {
  const [file, screenshot] = process.argv.slice(2);
  if (!file) {
    console.error('usage: node check.js <file.md> [output.png]');
    process.exit(2);
  }
  const blocks = [...fs.readFileSync(file, 'utf8').matchAll(/```mermaid\n([\s\S]*?)```/g)].map((m) => m[1]);
  if (blocks.length === 0) {
    console.error(`no mermaid block in ${file}`);
    process.exit(2);
  }

  const browser = await chromium.launch();
  const page = await browser.newPage({ viewport: { width: 1800, height: 1200 } });
  await page.setContent('<html><body style="background:#fff"><div id="out"></div></body></html>');
  await page.addScriptTag({ path: path.join(__dirname, 'node_modules/mermaid/dist/mermaid.min.js') });

  const results = await page.evaluate(async (codes) => {
    mermaid.initialize({ startOnLoad: false });
    const out = [];
    for (let i = 0; i < codes.length; i++) {
      try {
        const { svg } = await mermaid.render(`diagram${i}`, codes[i]);
        const holder = document.createElement('div');
        holder.innerHTML = svg;
        document.getElementById('out').appendChild(holder);
        // Mermaid renders some mistakes as visible text instead of throwing.
        const bad = holder.textContent.match(/Unsupported markdown[^\n]*|Syntax error[^\n]*/);
        out.push(bad ? `rendered with a problem: ${bad[0].slice(0, 60)}` : null);
      } catch (e) {
        out.push(String(e.message).split('\n').slice(0, 4).join(' | '));
      }
    }
    return out;
  }, blocks);

  if (screenshot) await page.screenshot({ path: screenshot, fullPage: true });
  await browser.close();

  let failed = 0;
  results.forEach((problem, i) => {
    console.log(`diagram ${i + 1}/${results.length}: ${problem ? 'FAIL - ' + problem : 'ok'}`);
    if (problem) failed++;
  });
  process.exit(failed ? 1 : 0);
})();
