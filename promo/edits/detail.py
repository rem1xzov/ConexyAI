from scan import *
for i,nums in [(7,list(range(80,435,6))),(9,list(range(110,585,8)))]:
 v=c.VideoCapture(path(i));a=[]
 for j in nums:
  v.set(1,j);f=v.read()[1];f=c.resize(f[262:762] if i==7 else f,(102,90));c.putText(f,str(j),(1,12),0,.38,(0,255,255));a.append(f)
 while len(a)%10:a.append(f)
 c.imwrite('m%d.jpg'%i,np.vstack([np.hstack(a[k:k+10]) for k in range(0,len(a),10)]))
