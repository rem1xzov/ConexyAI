from batch import *
v=c.VideoCapture('Lineup.mp4');p=output(768,'Lineup-v2',768,576,30)
for j in range(636):
 f=v.read()[1]
 if 576<=j<=611:
  roi=f[232:344,266:502];m=np.uint8(roi.min(2)<224)*255
  roi[:]=c.inpaint(roi,c.dilate(m,np.ones((7,7),np.uint8)),4,c.INPAINT_TELEA)
 p.stdin.write(f.tobytes())
p.stdin.close();p.wait()
a=np.loadtxt('track2.txt');v=c.VideoCapture(path(792));p=output(792,'Duel',720,746,30)
for j in range(656):
 f=v.read()[1]
 if 205<=j<=224:
  roi=f[296:404,493:711];m=np.uint8(roi.min(2)>54)*255
  roi[:]=c.inpaint(roi,c.dilate(m,np.ones((9,9),np.uint8)),6,c.INPAINT_TELEA)
 if j==205:f=prev.copy()
 if j==225:f[:]=251
 if 120<=j<=654 and j not in (225,349,572) and not(412<=j<=442 or 496<=j<=502):
  score,x,y,d=a[j]
  if j>=644:x,y,d=344,308,448
  if j in [159,226,291,351,358,372,373,389,390,399,404,405,463,470,503,504]:
   _,x,y,d=a[{159:158,226:227,291:292,351:352,358:359,372:371,373:374,389:388,390:391,399:398,404:403,405:406,463:463,470:471,503:505,504:505}[j]]
  if 361<=j<=367:x,y,d=454-(j-361)*4,185,76
  if 461<=j<=462:x,y,d=300+(j-461)*12,192+(j-461)*12,82
  if 573<=j<=584:x,y,d=440,202,39
  x,y=int(x),int(y);r=int(d*.558+2)
  inv=f.mean()>145 and j not in [226,291,503,504]
  light=tuple([int(252*min(1,(655-j)/15))]*3);dark=(6,6,6)
  if inv:light,dark=dark,light
  c.circle(f,(x,y),r,dark,-1,16);c.circle(f,(x,y),r,light,max(1,int(d*.008)),16)
  c.fillPoly(f,[np.int32(q) for q in polys(x,y,r*1.49)],light,lineType=16)
 prev=f;p.stdin.write(f.tobytes())
p.stdin.close();p.wait()

