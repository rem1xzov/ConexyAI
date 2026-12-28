from scan import *
for i in [7,9]:
 v=c.VideoCapture(path(i));old=None
 for j in range(int(v.get(7))):
  f=v.read()[1]
  if i==9 and 123<=j<182:
   z=f[360,:,1];x=np.where(z>225)[0];x=x[abs(x-360)<250];print(j,len(x),end=';') if j%4==0 else None
  if old is not None and np.mean(c.absdiff(old,f))>(32 if i==9 else 14): print(j,end=',')
  old=f
 print()
