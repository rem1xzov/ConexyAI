from batch import *
import math,functools
v=c.VideoCapture(path(772))
def at(j):
 v.set(1,j);return v.read()[1]
bases=[at(j) for j in [320,610,920,1440,0]]
H,W=960,1280
def curve(a,b,t):return np.clip((t-a)/(b-a),0,1)
def maskpts(x,y,w,phi=0):
 pts=polys(0,0,w)
 return [np.int32(q@np.array([[np.cos(phi),np.sin(phi)],[-np.sin(phi),np.cos(phi)]])+[x,y]) for q in pts]
def patch(f,k,j):
 a=f.copy()
 if k==4:
  a[120:760,301:979]=baseD[120:760,301:979]
  m=np.zeros(a.shape[:2],np.uint8);c.fillPoly(m,maskpts(640,449,510),255,16);c.copyTo(rain,m,a)
  return a
 if k==0:
  # fill only centre of paper
  a[126:681,332:945]=paper
  center=f[315:401,474:806].copy()
  phi=-1.24*np.exp(-((j-375)/32)**4)
  pts=maskpts(640,370,506,phi)
  c.fillPoly(a,pts,(19,17,14),16)
  for q in pts:
   c.polylines(a,[q],True,(241,240,244),5,16);c.polylines(a,[q],True,(14,14,15),2,16)
   for u in range(2):
    for l in range(14):
     r=(l+.5)/14
     pos=np.int32(((q[u]+q[5-u])*(1-r)+(q[u+1]+q[4-u])*r)/2)
     x,y=pos;d=(l*13+j//3)%12+3
     c.rectangle(a,(x-d,y-d),(x+d,y+d),(250,248,247),-1)
     c.putText(a,str(l%2),(x-4,y+4),0,.36,(20,20,20),1,16)
  a[320:397,480:800]=bases[0][320:397,480:800]
 elif k==1:
  a[104:699,337:640]=f[104:699,34:337][:,::-1];a[104:699,640:943]=f[104:699,943:1246][:,::-1]
  phi=.26*np.exp(-((j-709)/29)**2)
  pts=maskpts(640,405,535,phi)
  for q in pts:
   c.fillPoly(a,[q+[10,10]],(63,55,49),16);c.fillPoly(a,[q],(215,212,208),16);c.polylines(a,[q],True,(251,245,240),5,16)
   for u in range(2):
    for l in range(7):
     r=(l+.5)/7;pos=np.int32(((q[u]+q[5-u])*(1-r)+(q[u+1]+q[4-u])*r)/2)
     gear(a,pos,21,(j*.035)*(-1)**l,False)
  gear(a,(640,385),58,j*.028,True)
 elif k==2:
  a[140:693,363:917]=sky
  if 946<=j<=1031:a[139:704]=bases[2][139:704];a[140:693,363:917]=sky
  t=np.exp(-((j-990)/27)**4)
  for r in [-1,1]:
   x=np.linspace(-1,1,160);xx=640+x*(260+285*t)
   yy=387+(abs(x)-.5)*175*(1-t)+r*(85-38*t)+t*128*np.sin(x*3.4+j*.022)
   for d,col in [(95,(66,35,13)),(77,(38,201,253)),(61,(55,38,235)),(41,(40,168,250)),(25,(22,240,255)),(9,(202,253,254))]:
    coords=np.int32(np.stack((xx,yy+4*np.sin(x*28+j*.21+d)),1))
    c.polylines(a,[coords],False,col,d,16)
   for l in range(20):
    n=(l*17+j)%150;c.line(a,coords[n]+[0,25],coords[n+6]+[0,25],(32,222,250),4,16)
 elif k==3:
  a[110:760,390:890]=(6,20,3);a[552:740,295:985]=(6,20,3);a[792:]=f[779:780];a[792:]=a[781:782]
  m=np.zeros(a.shape[:2],np.uint8);pts=maskpts(640,409,460)
  c.fillPoly(m,pts,255,16);c.copyTo(code,m,a)
  c.polylines(a,pts,True,(93,246,36),6,16)
  for n in range(13):
   ang=n*.483+j*.045;z=np.array([np.cos(ang),np.sin(ang)])
   c.line(a,np.int32([640,394]+z*14),np.int32([640,394]+z*39),wheel[n],5,16)
  c.putText(a,'> conexy --agent coder',(50,884),1,1.9,(106,235,118),2,16)
  for x in range(28):c.rectangle(a,(714+17*x,850),(728+17*x,870),(100,220,75) if x<j%29 else (30,55,23),-1)
 return a
def gear(a,p,r,t,blue):
 u=np.arange(48)*np.pi/24+t;rr=np.tile([1,1,.8,.8],12)*r
 q=np.int32(p+np.stack([np.cos(u)*rr,np.sin(u)*rr],1))
 c.fillPoly(a,[q+[3,4]],(80,67,48),16);c.fillPoly(a,[q],(231,142,40) if blue else (187,180,171),16)
 c.circle(a,p,int(.63*r),(251,248,239),2,16);c.circle(a,p,int(.32*r),(31,185,253) if blue else (97,88,81),-1,16)
paper=np.full((555,613,3),(250,248,246),np.uint8);paper[::26]=236;paper[:,::26]=236
baseD=c.GaussianBlur(c.resize(bases[4][:,0:245],(1280,960)),(0,0),12)
rain=c.resize(np.uint8([[[92,52,254],[16,158,253],[91,219,67],[252,146,38],[254,90,90]]]),(1280,960))
rain=c.warpAffine(rain,c.getRotationMatrix2D((640,460),-65,.6),(1280,960),borderMode=c.BORDER_REPLICATE)
sky=np.hstack([bases[2][140:693,65:342],bases[2][140:693,943:1220]])
code=np.full((960,1280,3),(4,16,2),np.uint8)
for l in range(46):c.putText(code,'const agent = await conexy.run(task);  // '+str(l),(385,75+16*l),0,.53,(157,215,164),1,16)
wheel=[tuple(map(int,c.cvtColor(np.uint8([[[i*13,211,242]]]),c.COLOR_HSV2BGR)[0,0])) for i in range(13)]
still=[patch(f,i,0) for i,f in enumerate(bases)]
p=output(772,'Gravity-v2',1280,960,60);v.set(1,0)
def wipe(a,b,t):
 x=int(t*1280);f=a.copy();f[:,:x]=b[:,:x];c.line(f,(x,0),(x,960),(28,204,255),9,16);return f
for j in range(1816):
 orig=v.read()[1]
 if j<40 or j>=1766:f=still[4]
 elif j<274:
  f=still[4]
  for start,k in [(40,0),(84,2),(125,1),(162,3),(201,4),(225,0)]:
   if j>=start:f=wipe(f,still[k],curve(start,start+47,j)) if j<start+47 else still[k]
 elif j<1516:
  k=0 if j<521 else 1 if j<812 else 2 if j<1150 else 3
  if 521<=j<575 or 812<=j<872 or 1150<=j<1193:
   start,end=[(521,575),(812,872),(1150,1193)][k-1]
   f=wipe(still[k-1],still[k],curve(start,end,j))
  else:
   if 1205<=j<1370:
    a=still[3][:790];a=c.resize(a,(1280,960));s=.25+.75*(.5+.5*math.cos((j-1205)*np.pi/42))
    f=c.warpAffine(a,c.getRotationMatrix2D((640,480),0,s),(1280,960),borderMode=c.BORDER_WRAP)
   else:
    f=patch(orig,k,j)
 elif j<1680:
  tiles=[c.resize(still[k],(640,480)) for k in (0,1,2,3)];r=((j-1516)//12)%4
  tiles=tiles[r:]+tiles[:r];f=np.vstack([np.hstack(tiles[:2]),np.hstack(tiles[2:])])
 elif j<1720:f=orig
 else:
  f=still[4].copy();t=(j-1720)/43
  for u in range(6):
   for l in range(6):
    if (u*5+l*7)%17>t*18:f[150+u*100:250+u*100,340+100*l:440+100*l]=0
 p.stdin.write(f.tobytes())
p.stdin.close();p.wait()
