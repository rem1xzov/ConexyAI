const {chromium}=require('playwright-core'),fs=require('fs');
(async()=>{let b=await chromium.launch({channel:'chrome'}),p=await b.newPage({viewport:{width:390,height:770},deviceScaleFactor:2.8,isMobile:true,hasTouch:true});await p.route('https://**/*',r=>r.abort());
let open=async f=>{await p.goto(require('url').pathToFileURL(process.cwd()+'/'+f).href);await p.waitForTimeout(600)};
await open('initial.html');await p.screenshot({path:'old.jpg',fullPage:true,quality:96});await open('fix/index.html');
let snap=async name=>{await p.waitForTimeout(450);await p.screenshot({path:name+'.jpg',quality:96});await p.screenshot({path:name+'-sm.png',scale:'css'})};
let scroll=async y=>p.evaluate(y=>scrollTo({top:y,behavior:'instant'}),y);
let add=()=>p.getByText('В корзину',{exact:true}).tap();
await snap('main');await add();await p.waitForTimeout(1800);await scroll(490);await snap('list');await p.locator('.album').nth(1).tap();await snap('selected');await scroll(0);await snap('second');await add();await p.waitForTimeout(1800);await scroll(4000);await snap('total');console.log(await p.locator('#cartTotal').innerText());await scroll(0);
await open('fix/index.html');fs.mkdirSync('spin',{recursive:true});for(let i=0;i<72;i++){await p.evaluate(t=>{for(let a of document.getAnimations())if(a.effect.getTiming().iterations===Infinity){a.pause();a.currentTime=t}},i*1000/24);await p.screenshot({path:'spin/'+i+'.jpg',quality:93})}await b.close()})().catch(e=>{console.error(e);process.exit(1)})

