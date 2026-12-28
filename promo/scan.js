const {chromium}=require('playwright-core');
(async()=>{let b=await chromium.launch({channel:'chrome'}),p=await b.newPage();await p.goto('https://conexyai.ru',{waitUntil:'domcontentloaded',timeout:8000});await p.waitForTimeout(1400);console.log((await p.locator('body').innerText()).slice(0,400));console.log(await p.locator('input').evaluateAll(a=>a.map(x=>x.type)));await b.close()})()

