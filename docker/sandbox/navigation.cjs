'use strict';
const fs = require('node:fs');
const path = require('node:path');
const {pathToFileURL} = require('node:url');
const {spawn} = require('node:child_process');

const args = JSON.parse(Buffer.from(process.argv[2], 'base64').toString('utf8'));
const root = fs.realpathSync(process.cwd());
const file = fs.realpathSync(path.resolve(root, args.path));
const rel = path.relative(root, file);
if (rel.startsWith('..') || path.isAbsolute(rel) || !fs.statSync(file).isFile() || fs.statSync(file).size > 2000000)
    throw Error('Expected a project source file up to 2 MB');
const language = {'.ts':'typescript','.tsx':'typescriptreact','.js':'javascript','.jsx':'javascriptreact','.py':'python'}[path.extname(file)];
if (!language) throw Error('Unsupported language. Use grep.');
const textDocument = {uri:pathToFileURL(file).href};
const position = {line:(args.line ?? 1)-1, character:(args.column ?? 1)-1};
const base = {textDocument,position};
const operations = new Map([
    ['definition',['textDocument/definition',base]],
    ['hover',['textDocument/hover',base]],
    ['implementation',['textDocument/implementation',base]],
    ['documentSymbol',['textDocument/documentSymbol',{textDocument}]],
    ['workspaceSymbol',['workspace/symbol',{query:args.query || ''}]],
    ['prepareCallHierarchy',['textDocument/prepareCallHierarchy',base]],
    ['references',['textDocument/references',{...base,context:{includeDeclaration:true}}]],
    ['renamePreview',['textDocument/rename',{...base,newName:args.new_name}]]
]);
const op = operations.get(args.operation);
if (!op || (args.operation==='renamePreview' && !args.new_name)) throw Error('Invalid operation or missing new_name');
const server = language==='python' ? 'pyright/langserver.index.js' : 'typescript-language-server/lib/cli.mjs';
const child = spawn(process.execPath,[path.join(__dirname,'node_modules',server),'--stdio'],{stdio:['pipe','pipe','ignore']});
const send = msg => {
    const body=Buffer.from(JSON.stringify({jsonrpc:'2.0',...msg}));
    child.stdin.write('Content-Length: '+body.length+'\r\n\r\n');
    child.stdin.write(body);
};
const timer=setTimeout(()=>finish('LSP timeout',1),40000);
let done=false;
function finish(text,code){
    if(done)return;
    done=true;
    clearTimeout(timer);
    process.exitCode=code;
    console.log(text.length>24000 ? text.slice(0,24000)+'… truncated' : text);
    child.kill();
}
child.on('close',()=>finish('Language server stopped',1));
child.on('error',e=>finish(e.message,1));
child.stdin.on('error',e=>finish(e.message,1));
function handle(msg){
    if(msg.method){
        if(msg.id!=null) send({id:msg.id,result:msg.method==='workspace/configuration'?msg.params.items.map(()=>null):null});
        return;
    }
    if(msg.error)return finish(JSON.stringify(msg.error),1);
    if(msg.id===1){
        send({method:'initialized',params:{}});
        send({method:'textDocument/didOpen',params:{textDocument:{...textDocument,languageId:language,version:1,text:fs.readFileSync(file,'utf8')}}});
        send({id:2,method:op[0],params:op[1]});
    }else if(msg.id===2)finish(JSON.stringify(msg.result ?? null),0);
}
let buffer=Buffer.alloc(0);
child.stdout.on('data',chunk=>{
    buffer=Buffer.concat([buffer,chunk]);
    while(!done){
        const h=buffer.indexOf('\r\n\r\n');
        if(h<0){if(buffer.length>4096)finish('Invalid LSP framing',1);return;}
        const n=Number(/Content-Length:\s*(\d+)/i.exec(buffer.subarray(0,h).toString())?.[1]);
        if(!n || n>8000000)return finish('Invalid LSP message size',1);
        if(buffer.length<h+4+n)return;
        handle(JSON.parse(buffer.subarray(h+4,h+4+n)));
        buffer=buffer.subarray(h+4+n);
    }
});
const rootUri=pathToFileURL(root).href;
send({id:1,method:'initialize',params:{processId:process.pid,rootUri,workspaceFolders:[{uri:rootUri,name:'project'}],capabilities:{}}});
