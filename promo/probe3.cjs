const fs=require('fs'),http=require('http'),{chromium}=require('playwright-core');
let s=http.createServer((r,w)=>{let f='../frontend/dist'+(r.url=='/'?'/index.html':r.url.split('?')[0]);if(!fs.existsSync(f)){w.writeHead(404);return w.end()}w.setHeader('content-type',f.endsWith('.js')?'text/javascript':f.endsWith('.css')?'text/css':f.endsWith('.svg')?'image/svg+xml':'text/html');w.end(fs.readFileSync(f))}).listen(39517,'127.0.0.1');
;(async()=>{let b=await chromium.launch({channel:'chrome'}),p=await b.newPage({locale:'ru-RU',colorScheme:'dark',viewport:{width:414,height:736},deviceScaleFactor:2.61,isMobile:true,hasTouch:true});
await p.route('**/*',r=>{let u=new URL(r.request().url()),a=u.pathname;if(u.hostname!='127.0.0.1')return r.abort();if(!a.startsWith('/api/'))return r.continue();return r.fulfill({json:a.endsWith('/session')?{token:'demo',expiresAtUtc:'2032-01-01T00:00:00Z'}:a.endsWith('/me')?{email:'demo@example.org',displayName:'Conexy',tier:'Pro',isAdmin:false}:[]})});
p.setDefaultTimeout(2000);await p.routeWebSocket(/.*/,ws=>ws.onMessage(m=>{if(String(m).includes("protocol"))ws.send("{}\x1e")}));await p.goto('http://127.0.0.1:39517');let pause=t=>p.waitForTimeout(t);await pause(1400);await p.addStyleTag({content:".conn-banner{display:none!important}"});
let info=async()=>console.log((await p.locator('body').innerText()).slice(0,350),await p.locator('button:visible').evaluateAll(a=>a.map(e=>e.title||e.ariaLabel||e.innerText).slice(-20)));
await p.locator("button:visible").nth(1).click();await pause(400);await info();await p.screenshot({path:"probe.png",scale:"css"});await p.touchscreen.tap(395,400);await pause(400);await p.locator("button:visible").nth(4).click({timeout:600});await pause(300);await info();await b.close();s.close()})().catch(e=>{console.error(e);process.exit(1)})




