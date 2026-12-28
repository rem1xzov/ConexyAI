const fs = require('fs');
const h = fs.readFileSync('index.html', 'utf8');
const ids = [...h.matchAll(/id="([^"]+)"/g)].map(m => m[1]);
const used = [...h.matchAll(/\$\("([^"]+)"\)/g)].map(m => m[1]);
const missing = used.filter(u => !ids.includes(u));
console.log('ids:', ids.join(','));
console.log('missing:', missing.join(',') || 'none');
