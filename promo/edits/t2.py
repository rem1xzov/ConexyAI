from batch import *
v=c.VideoCapture(path(792));ref=c.imread('obi2.jpg',0)[123:533,144:554];ref=np.float32(ref<17)
templates=[(d,c.resize(ref,(d,d),interpolation=c.INTER_AREA)) for d in sorted(set(round(q) for q in np.geomspace(11,119,38)))]
out=[]
for j in range(656):
 f=v.read()[1]
 if j<107 or j>643:out.append([0]*4);continue
 if f.mean()>135:f=255-f
 g=c.cvtColor(f,c.COLOR_BGR2GRAY);g=c.resize(np.float32(g<27),(180,187),interpolation=c.INTER_AREA)
 g+=np.random.default_rng(42).normal(0,.01,g.shape).astype(np.float32);g=c.copyMakeBorder(g,18,18,30,30,c.BORDER_REFLECT)
 best=(0,0,0,0)
 for d,t in templates:
  _,val,_,(x,y)=c.minMaxLoc(c.matchTemplate(g,t,c.TM_CCOEFF_NORMED))
  best=max(best,(val,(x-30+d/2)*4,(y-18+d/2)*4,4*d))
 out.append(best)
np.savetxt('track2.txt',out,fmt='%.3f')

