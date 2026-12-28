const fs=require('fs'),{createCanvas,loadImage}=require('@napi-rs/canvas'),ff=require('ffmpeg-static'),{spawn}=require('child_process');
const c=createCanvas(1080,1920),g=c.getContext('2d'),cream='#fff5e3',ink='#161311',orange='#ff6919',read=f=>fs.readFileSync(f,'utf8').trim(),src=read('initial.html').split(/\r?\n/),fix=read('fix/index.html').split(/\r?\n/),D=27;
let buf=Buffer.alloc(D*96000);for(let n=0;n<D*48000;n++){let t=n/48000,u=t%.5,v=t%.25,b=t%2,h=[55,65.406,49,41.2][Math.floor(t/2)%4],S=x=>Math.sin(6.283*x),E=Math.exp,r=Math.random()-.5;let z=.39*S(51*u-2.2*E(-38*u))*E(-14*u)+.14*r*E(-72*v)+.19*S(h*b)*E(-1.5*(b%1))+.08*S(2*h*b)*E(-2*u);if(b%.99999>.5)z+=r*.34*E(-20*u);for(let k of [3,4,6,9])z+=.04*S(h*k*v)*E(-12*v)*[1,.12,.48,.12][Math.floor(t*4)%4];if(t>10&&t<12)z=z*.23+.08*S(200*b+180*b*b)*E(-6*u);buf.writeInt16LE(31000*Math.tanh(z)*Math.min(1,(D-t)*3,t*80),n*2)}fs.writeFileSync('sound.raw',buf);
const rect=(x,y,w,h,col)=>{g.fillStyle=col;g.fillRect(x,y,w,h)},tx=(s,x,y,size,col=cream,font='Arial',max=900)=>{g.fillStyle=col;g.font='bold '+size+'px '+font;g.fillText(s,x,y,max)},ease=x=>1-(1-Math.max(0,Math.min(1,x)))**3;
(async()=>{let img={};for(let k of ['old','main','list','selected','second','total'])img[k]=await loadImage(k+'.jpg');
let out=spawn(ff,('-loglevel error -y -f rawvideo -pix_fmt rgba -s 1080x1920 -r 24 -i pipe:0 -f s16le -ar 48000 -ac 1 -i sound.raw -c:v libx264 -threads 6 -preset veryfast -crf 16 -pix_fmt yuv420p -c:a aac -b:a 192k -movflags +faststart IG​LA.mp4'.replace(/[^\x20-\x7e]/g,'')).split(' '),{stdio:['pipe','inherit','inherit']});
for(let i=0;i<24*D;i++){let t=i/24;rect(0,0,1080,1920,ink);
function pic(im,cy,w=1000,y=980){let f=w/390;g.drawImage(im,540-w/2,y-cy*f,w,w*im.height/im.width)}
function top(s){rect(0,0,1080,290,ink);tx('ConexyAI',76,126,44,orange);tx(s,74,236,68)}
function foot(s){rect(0,1580,1080,340,ink);tx(s,75,1690,49)}
function prompt(file,title,start){tx('ConexyAI   /   Coder',78,194,44,orange);tx(title,76,377,86);let lines=[''];g.font='bold 54px Arial';for(let word of read(file).split(' ')){if(g.measureText(lines.at(-1)+word).width>888)lines.push('');lines[lines.length-1]+=word+' '}lines.forEach((s,j)=>{g.save();let a=ease((t-start-j*.047)*6);g.globalAlpha=a;tx(s,80,540+j*74+22*(1-a),54);g.restore()});tx('conexyai.ru',80,1660,46,orange)}
if(t<2){pic(await loadImage('spin/'+i+'.jpg'),416,1460-90*ease(t*1.6));top('ИИ сделал магазин.');foot('С первого раза?')}
else if(t<7){prompt('prompt.txt','01   /   Запрос',2)}
else if(t<10){top('Код из файла агента');tx('02.599   Workspace is empty.',68,405,43,cream,'Consolas');tx('17.886   file_write   index.html',68,487,43,orange,'Consolas');g.save();g.beginPath();g.rect(64,555,917,974);g.clip();let a=(t-7)/3* (src.length-21);for(let j=0;j<21;j++){let k=Math.floor(a)+j;tx(String(k+1),65,610+j*52-a%1*52,29,'#948679','Consolas');tx((src[k]||'').slice(0,37),162,610+j*52-a%1*52,36,[cream,'#ffc177','#adbfb0'][Math.floor(k/4)%3],'Consolas')}g.restore();foot('17.893   '+ "File 'index.html' written.")}
else if(t<12.5){pic(img.old,864,1010+280*ease((t-10)*1.8));top('На телефоне — вот это.');foot('Текст залез на цену.');g.strokeStyle=orange;g.lineWidth=9;g.beginPath();g.ellipse(715,1017,240,92,-.1,0,Math.PI*2*ease((t-10.4)*2));g.stroke()}
else if(t<16.5){prompt('fix.txt','02   /   Правка',12.5);if(t>14){tx('.album .a-title {',80,1295,48,cream,'Consolas');tx('  display:block;',80,1360,52,orange,'Consolas');tx('}',80,1425,48,cream,'Consolas')}}
else if(t<19){pic(img.list,400,1070,995);top('Цена больше не мешает.');foot('В корзине уже 2 490 ₽')}
else if(t<21){pic(t<19.45?img.list:img.selected,400,1070,995);top('Беру второй альбом.');foot('Ещё 3 190 ₽');let d=t-19.25;if(d>0&&d<.5){g.strokeStyle=orange;g.lineWidth=8;g.beginPath();g.arc(843,1000,20+d*120,0,7);g.stroke()}}
else if(t<22.5){pic(img.second,508,1000,925);top('Цена изменилась.');foot('Добавляю в корзину.')}
else if(t<25){pic(img.total,470,1010,920);top('А сумма сходится?');foot('2 490 + 3 190 = 5 680 ₽')}
else{pic(await loadImage('spin/'+(i-600)+'.jpg'),418,1330+65*(t-25));top('Две попытки. Один сайт.');foot('Что проверить дальше?');tx('conexyai.ru',76,1770,45,orange)}
rect(0,1908,1080*t/D,12,orange);if(!out.stdin.write(c.data()))await new Promise(r=>out.stdin.once('drain',r))}
out.stdin.end()})()

