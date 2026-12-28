const {chromium}=require('playwright-core'),fs=require('fs');
(async()=>{let b=await chromium.launch({channel:'chrome'}),p=await b.newPage({viewport:{width:900,height:900}});p.on('pageerror',e=>console.log(e.message));await p.addInitScript(()=>{window.requestAnimationFrame=f=>window.tick=f});await p.goto(require('url').pathToFileURL(process.cwd()+'/site/index.html').href);await p.evaluate(()=>window.start=performance.now());fs.mkdirSync('frames',{recursive:true})
let beats=[187,197,207,228,245,255,266,275,287,302,323,332,341,364,383,401,422,439,460,478,486,495,507,514,534,553];
for(let i=145;i<587;i++){
let j=beats.indexOf(i);if(beats.includes(i+1))await p.mouse.up()
if(j>=0){if([0,4,10,14,18,22].includes(j))await p.mouse.click([241,379,520,657,795,241][[0,4,10,14,18,22].indexOf(j)],670);let k=[3,5,7,10,7,8,9,7,5,3,7,9,11,12,10,8,7,6,3,5,7,8,10,12,7,3][j];await p.mouse.move(64+55*k,840);await p.mouse.down();if(j%4==0)console.log(i,(await p.locator('body').innerText()).split('\n').slice(2,5))}
await p.evaluate(i=>window.tick(window.start+1000*(i-144)/30),i);await p.screenshot({path:'frames/'+i+'.jpg',quality:95})}
await b.close()})().catch(e=>{console.error(e);process.exit(1)})
