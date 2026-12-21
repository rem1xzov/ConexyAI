import http from 'node:http';
import fs from 'node:fs';
import path from 'node:path';
import {spawn,execFileSync} from 'node:child_process';
import {randomUUID} from 'node:crypto';

const key=process.env.DEEPSEEK_API_KEY;
if(!key)throw Error('Missing DEEPSEEK_API_KEY');
delete process.env.DEEPSEEK_API_KEY;
const model='deepseek-flash',nonce=randomUUID();
const dest=path.resolve(process.argv[2]||'eval-results/paired-live');
fs.mkdirSync(dest,{recursive:true});
const dotnet=process.env.DOTNET_BIN||'dotnet';
const dll=path.resolve('ConexyAI.Tests/bin/Release/net9.0/ConexyAI.Tests.dll');
const opencode=process.env.OPENCODE_BIN||'opencode';
const evalArgs=[dll,'eval'];
const invoke=(...args)=>execFileSync(dotnet,[...evalArgs,...args],{encoding:'utf8',windowsHide:true});
const tasks=invoke('--list').split(/\r?\n/).filter(Boolean).map(x=>x.split(/\s/)[0]).slice(0,8).filter(t=>process.argv.length<4||process.argv.slice(3).includes(t));
const scores=path.join(dest,'scores.json');
const results=fs.existsSync(scores)?JSON.parse(fs.readFileSync(scores)):[];
let active;
const server=http.createServer(async(req,res)=>{
    if(req.method!=='POST'||!req.url.endsWith('/chat/completions')||req.headers.authorization!=='Bearer '+nonce){
        res.writeHead(403);res.end();return;
    }
    const stats=active;
    try{
        let body='';
        req.setEncoding('utf8');
        for await(const data of req)body+=data;
        const payload=JSON.parse(body);
        payload.model=model;
        payload.thinking={type:'disabled'};
        delete payload.reasoning_effort;
        payload.max_tokens=8192;
        delete payload.max_completion_tokens;
        if(payload.stream)payload.stream_options={include_usage:true};
        const upstream=await fetch('https://api.deepseek.com/v1/chat/completions',{
            method:'POST',headers:{authorization:'Bearer '+key,'content-type':'application/json'},
            body:JSON.stringify(payload),signal:AbortSignal.timeout(150000)});
        res.writeHead(upstream.status,{'content-type':upstream.headers.get('content-type')||'application/json'});
        let raw='';
        const decoder=new TextDecoder();
        for await(const chunk of upstream.body){raw+=decoder.decode(chunk,{stream:true});res.write(chunk);}
        let last;
        if(payload.stream){
            for(const line of raw.split('\n'))if(line.startsWith('data:')&&!line.includes('[DONE]')){
                try{const item=JSON.parse(line.slice(5));if(item.usage)last=item;}catch{}
            }
        }else last=JSON.parse(raw);
        if(!upstream.ok){console.error('DeepSeek HTTP',upstream.status);stats.errors.push(upstream.status);}
        else if(last?.usage){
            const u=last.usage;
            stats.calls++;
            stats.input+=u.prompt_tokens;
            stats.cached+=u.prompt_cache_hit_tokens??u.prompt_tokens_details?.cached_tokens??0;
            stats.output+=u.completion_tokens;
            stats.tokens+=u.total_tokens;
            stats.model=last.model;
        }else stats.errors.push('missing usage');
        res.end();
    }catch(err){console.error(err.name,err.cause?.code);stats.errors.push(err.name);res.destroy();}
});
await new Promise(resolve=>server.listen(0,'127.0.0.1',resolve));
const url='http://127.0.0.1:'+server.address().port+'/v1';
const env={...process.env,OPENCODE_DISABLE_AUTOUPDATE:'1',OPENCODE_DISABLE_PROJECT_CONFIG:'1',OPENCODE_DISABLE_EXTERNAL_SKILLS:'1'};
for(const name of ['XDG_CONFIG_HOME','XDG_DATA_HOME','XDG_CACHE_HOME','XDG_STATE_HOME'])env[name]=path.join(dest,'.cli',name);
env.OPENCODE_CONFIG_CONTENT=JSON.stringify({
    enabled_providers:['deepseek'],provider:{deepseek:{models:{'deepseek-flash':{name:'DeepSeek Flash',limit:{context:128000,output:8192},tool_call:true}},options:{baseURL:url,apiKey:nonce}}},
    share:'disabled',agent:{build:{steps:60}},
    permission:{external_directory:'deny',task:'deny',webfetch:'deny',websearch:'deny',
        bash:{'*':'deny','node report.js':'allow','node --test':'allow','npm test':'allow'}}
});
const run=(exe,args,options)=>new Promise((resolve,reject)=>{
    const start=performance.now();
    const proc=spawn(exe,args,{...options,windowsHide:true,stdio:['ignore','pipe','pipe']});
    const timer=setTimeout(()=>proc.kill(),610000);
    proc.on('error',reject);
    proc.stdout.resume();

    proc.stderr.on('data',data=>{
        if(/configuration is invalid|configinvalid|modelnotfound/i.test(String(data)))console.error('CLI configuration error');
    });
    proc.on('close',code=>{clearTimeout(timer);resolve({code,seconds:(performance.now()-start)/1000});});
});
try{
    for(const [index,id] of tasks.entries()){
        for(const who of process.env.CONEXY_RECHECK==='1'?['Conexy']:index%2?['OpenCode','Conexy']:['Conexy','OpenCode']){
            if(results.some(r=>r.id===id&&r.who===who))continue;
            const out=path.join(dest,id,who+'-'+randomUUID().slice(0,8));
            active={id,who,input:0,cached:0,output:0,tokens:0,calls:0,errors:[]};
            console.log('Start',id,who);
            let session,grade;
            if(who==='Conexy'){
                session=await run(dotnet,[...evalArgs,'--only',id,'--out',out],{env:{...process.env,
                    AiUpstream__DeepSeek__BaseUrl:url,AiUpstream__DeepSeek__ApiKey:nonce,AiUpstream__DeepSeek__FlashModel:model}});
                grade=JSON.parse(fs.readFileSync(path.join(out,'results.json')))[0];
                session.seconds=grade.Seconds;
            }else{
                invoke('--only',id,'--fixture','--out',out);
                const prompt=fs.readFileSync(path.join(out,'prompt.txt'),'utf8');
                for(const name of ['XDG_CONFIG_HOME','XDG_DATA_HOME','XDG_CACHE_HOME','XDG_STATE_HOME'])env[name]=path.resolve('.tmp-build','oc-'+randomUUID().slice(0,8),name);
                session=await run(opencode,['run','--format','json','--model','deepseek/deepseek-flash','--',prompt],{cwd:path.join(out,'project'),env});
                invoke('--only',id,'--score','--out',out);
                grade=JSON.parse(fs.readFileSync(path.join(out,'score.json')));
            }
            if(!active.tokens||active.errors.length)throw Error('Missing or incomplete provider metrics, CLI status '+session.code);
            Object.assign(active,{seconds:session.seconds,pass:!!grade.Functional&&session.code===0,precise:!grade.PrecisionNotes.length,folder:path.relative(dest,out)});
            results.push(active);
            fs.writeFileSync(scores,JSON.stringify(results,null,2));
            console.log(who,active.pass,active.tokens,active.seconds.toFixed(1),active.model);
        }
    }
}finally{server.close();}
