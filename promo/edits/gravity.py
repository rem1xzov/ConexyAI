from batch import *
v=c.VideoCapture(path(772));bg=[]
for i,j in enumerate([320,640,1080,1440]):
 v.set(1,j);f=v.read()[1]
 if i==0:
  f[138:673,353:928]=(250,248,249)
 elif i in [1,2]:
  # rebuild centre with background from side strips
  f[:,372:640]=f[:,104:372][:,::-1];f[:,640:908]=f[:,908:1176][:,::-1]
  if i==2:f[:,640:]=f[:,:640][:,::-1]
 else:
  f[118:750,390:890]=(9,24,3);f[790:]=f[752:753]
 bg.append(f)
y,x=np.mgrid[:960,:1280].astype(np.float32)
dark=np.uint8(np.exp(-((x-640)**2+(y-459)**2)/150000)[:,:,None]*[46,16,12])
grad=c.resize(np.uint8([[[92,52,254],[16,158,253],[91,219,67],[252,146,38],[254,90,90]]]),(1280,960))
grad=c.warpAffine(grad,c.getRotationMatrix2D((640,460),-65,.6),(1280,960),borderMode=c.BORDER_REPLICATE)
def pose(f,j,k,cx=640,cy=430,w=550):
 t=j/60; w=w*(1+.024*np.sin(t*5));lines=polys(cx,cy,w)
 for n,q in enumerate(lines):
  q[:,1]+=np.sin(t*4+n*2)*9
  if k==2:q[:,1]+=np.sin(t*6+q[:,0]*.011)*35
  pts=np.int32(q)
  if k==4:
   r=np.int32(q-[cx-325,cy-325]);a=np.zeros((650,650),np.uint8);c.fillPoly(a,[r],255,16);part=f[cy-325:cy+325,cx-325:cx+325];c.copyTo(grad[cy-325:cy+325,cx-325:cx+325],a,part)
  else:
   colors=[(24,22,25),(255,246,225),(18,223,255),(70,255,86)]
   if k==1:
    for d in range(16,0,-3):c.fillPoly(f,[pts+d],(73+d*4,63+d*4,45+d*4),16)
   c.fillPoly(f,[pts],colors[k],16)
   if k==0 or k==3:
    c.fillPoly(f,[np.int32((q-[cx,cy])*[.91,.84]+[cx,cy+(n-.5)*29])],(251,249,249) if k==0 else (7,21,2),16)
   for side in [0,1]:
    a,b=q[side],q[side+1];m=(q[5-side]+a)/2 if side==0 else (q[4]+a)/2
    end=(q[4-side]+b)/2
    for z in range(10):
     u=(z+.5)/10;pt=np.int32(m*(1-u)+end*u)
     if k==1:
      ang=np.arange(20)*np.pi/10+t*(1-2*(z%2))
      gear=np.int32(pt+np.stack([np.cos(ang),np.sin(ang)],1)*np.tile([16,11],10)[:,None])
      c.fillPoly(f,[gear],(166,151,134),16);c.circle(f,pt,6,(250,248,249),-1,16)
     elif k in (0,3):c.putText(f,str((z+j//9)%2) if k==3 else '+x=9'[z%4],pt-[7,-6],0,.56,(83,243,79) if k==3 else (20,20,20),2,16)
   if k==2:
    for d,col in [(13,(26,52,252)),(5,(240,247,255))]:c.polylines(f,[np.int32([(q[l]+q[5-l])/2 for l in range(3)])],False,col,d,16)
 return f
def scene(k,j):
 if k==4:return pose(dark.copy(),j,4,640,470,510)
 f=bg[k].copy()
 if k==3:
  for row in range(19):
   c.putText(f,format((row+1)*j,'037b'),(405,148+row*32),0,.41,(20,63,14),1,16)
  c.putText(f,'> conexy  --agent coder',(58,868),1,1.8,(99,250,104),2,16)
  for a in range(18):c.rectangle(f,(742+24*a,841),(759+24*a,861),(44,222,70) if a<j%120//6 else (25,70,30),-1)
 if k==0:
  for l in range(367,883,24):c.line(f,(l,145),(l,670),(238,235,233))
  for l in range(160,675,24):c.line(f,(367,l),(880,l),(238,235,233))
 if k==2:
  for z in range(24):
   xx=int(640+245*np.sin(1.7*z+j*.008));yy=int(340+290*np.cos(2.5*z+j*.012))
   c.ellipse(f,(xx,yy),(37,9),z*23,0,180,(126,120,59),5,16)
 pose(f,j,k,640,410,461 if k==3 else 562)
 scale=1.03+.032*np.sin(j*.025)
 return c.warpAffine(f,c.getRotationMatrix2D((640,415),1.25*np.sin(j*.022),scale),(1280,960),borderMode=c.BORDER_REFLECT)
p=output(772,'Gravity',1280,960,60)
for j in range(1816):
 k=4 if j<75 or j>=1680 else 0 if j<558 else 1 if j<838 else 2 if j<1180 else 3
 if 1515<=j<1680:
  tiles=[c.resize(scene(i,j),(640,480)) for i in range(4)]
  f=np.vstack([np.hstack(tiles[:2]),np.hstack(tiles[2:])])
  if j>1630:
   a=(j-1630)/50;f=c.addWeighted(f,1-a,scene(4,j),a,0)
 else:
  f=scene(k,j)
  for b,old in [(75,4),(558,0),(838,1),(1180,2)]:
   if b<=j<b+55:
    u=(j-b)/55;z=int(1280*u);g=scene(old,j)
    if not z:f=g
    if z:f[:,z:]=g[:,z:];c.line(f,(z,0),(z,960),(81,227,255),8,16)
 if 1228<=j<1270:
  f=np.tile(c.resize(f,(320,240)),(4,4,1))
 p.stdin.write(f.tobytes())
p.stdin.close();assert p.wait()==0

