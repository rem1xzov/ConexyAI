const fs=require('fs'),http=require('http'),{chromium}=require('playwright-core');
let s=http.createServer((r,w)=>{let f='../frontend/dist'+(r.url=='/'?'/index.html':r.url.split('?')[0]);if(!fs.existsSync(f)){w.writeHead(404);return w.end()}w.setHeader('content-type',f.endsWith('.js')?'text/javascript':f.endsWith('.css')?'text/css':f.endsWith('.svg')?'image/svg+xml':'text/html');w.end(fs.readFileSync(f))}).listen(39517,'127.0.0.1');
;(async()=>{let b=await chromium.launch({channel:'chrome'}),p=await b.newPage({locale:'ru-RU',colorScheme:'dark',viewport:{width:414,height:736},deviceScaleFactor:2.61,isMobile:true,hasTouch:true});
await p.route('**/*',r=>{let u=new URL(r.request().url()),a=u.pathname;if(u.hostname!='127.0.0.1')return r.abort();if(!a.startsWith('/api/'))return r.continue();if(a.endsWith("/usage"))return r.fulfill({status:404});return r.fulfill({json:a.endsWith('/session')?{token:'demo',expiresAtUtc:'2032-01-01T00:00:00Z'}:a.endsWith('/me')?{email:'demo@example.org',displayName:'Conexy',tier:'Pro',isAdmin:false}:[]})});
p.setDefaultTimeout(2000);await p.routeWebSocket(/.*/,ws=>ws.onMessage(m=>{if(String(m).includes("protocol"))ws.send("{}\x1e")}));await p.goto('http://127.0.0.1:39517');let pause=t=>p.waitForTimeout(t);await pause(1400);await p.addStyleTag({content:".conn-banner{display:none!important}"});
const {createCanvas,loadImage}=require('@napi-rs/canvas'),ff=require('ffmpeg-static'),{spawn}=require('child_process');
let a=createCanvas(1080,1920),c=a.getContext('2d'),proc,id,frames;
async function start(n){id=n;frames=0;proc=spawn(ff,('-loglevel error -y -f rawvideo -pix_fmt rgba -s 1080x1920 -r 12 -i pipe:0 -f s16le -ar 48000 -ac 1 -i beat.raw -t 12 -af afade=t=out:st=11:d=1,volume=0.45 -c:v libx264 -threads 5 -preset veryfast -crf 16 -pix_fmt yuv420p -c:a aac -movflags +faststart Conexy-'+n+'.mp4').split(' '),{stdio:['pipe','inherit','inherit']})}
async function take(label,num,point){
let img=await loadImage(await p.screenshot({type:'png'}));
c.fillStyle='#19191c';c.fillRect(0,0,1080,1920);
c.fillStyle='white';c.font='bold 54px Arial';c.fillText(label,74,175,920);
c.drawImage(img,126,244,828,1472);
c.font='bold 43px Arial';c.fillStyle='#eba7bc';c.fillText('conexyai.ru',126,1790);
for(let f=0;f<num;f++){c.save();if(point&&f>=num-4){c.strokeStyle='#ffabc6';c.lineWidth=5;c.beginPath();c.arc(126+2*point[0],244+2*point[1],26+5*(f-num+4),0,7);c.stroke()}
if(!proc.stdin.write(a.data()))await new Promise(r=>proc.stdin.once('drain',r));c.restore();frames++}
}
async function finish(){console.log(id,frames);let done=new Promise(r=>proc.on('close',r));proc.stdin.end();await done}
async function tap(x,y){await p.touchscreen.tap(x,y);await pause(380)}
async function write(msg,label){await tap(95,650);for(let part of msg.match(/.{1,4}/gu)){await p.keyboard.insertText(part);await take(label,2)}await take(label,144-frames)}
await start(1);await take('Где в ConexyAI открыть агента?',22,[23,26]);await tap(23,26);await take('В меню выбираю «Агент»',28,[174,140]);await tap(174,140);await take('Открылся режим Coder',22);await write('Найди причину падения сборки. Пока ничего не меняй.','Сначала прошу найти причину');await finish();
await p.reload();await pause(1100);await p.addStyleTag({content:'.conn-banner{display:none!important}'});
await start(2);await take('Как приложить код к вопросу?',28,[45,695]);await tap(45,695);await take('В меню есть «Импортировать код»',44);await info2();await finish2();
async function info2(){console.log(await p.locator('body').innerText());await p.screenshot({path:'menu.png',scale:'css'})}
async function finish2(){await take('Можно выбрать и обычный файл',72);await finish()}
await b.close();s.close()})().catch(e=>{console.error(e);process.exit(1)})

