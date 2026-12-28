from scan import *
for i,ns in [(9,[1,18,40,60,78,88,92,103,109,119,122,123]),(7,[0,20,45,68,85,90,97,103,105,107,108,109]),(1,list(range(0,144,12)))]:
 v=c.VideoCapture(path(i) if i!=1 else '../Conexy-1.mp4');a=[]
 for j in ns:
  v.set(1,j);f=v.read()[1];a.append(c.resize(f[262:762] if i==7 else f,(130,130 if i!=1 else 230)))
 c.imwrite('in%d.jpg'%i,np.vstack([np.hstack(a[k:k+6]) for k in [0,6]]))


