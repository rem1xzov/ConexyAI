from new import *
for name,p in [('l','Lineup.mp4'),('s',path(792))]:
 v=c.VideoCapture(p);n=int(v.get(7));print(name,n,v.get(3),v.get(4),v.get(5));a=[]
 for j in (np.linspace(n-90,n-1,12) if name=='l' else np.linspace(0,n-1,24)):
  v.set(1,int(j));f=v.read()[1];a.append(c.resize(f,(156,130)))
 c.imwrite(name+'s.jpg',np.vstack([np.hstack(a[k:k+6]) for k in range(0,len(a),6)]))
