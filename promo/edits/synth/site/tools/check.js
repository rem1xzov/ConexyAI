const fs = require('fs');
const h = fs.readFileSync('index.html', 'utf8');
const ids = ['stage','oled','hudNote','hudFreq','hudPreset','controls','presets','keys'];
let ok = true;
for (const id of ids) {
  const found = h.includes('id="' + id + '"');
  console.log(id, found ? 'OK' : 'MISSING');
  if (!found) ok = false;
}
console.log('external refs:', /https?:\/\//.test(h) ? 'FOUND' : 'none');
console.log('size:', h.length);
process.exit(ok ? 0 : 1);
