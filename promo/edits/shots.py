from new import *
for i,ns in [(768,[180,260,307,330,395]),(769,[0,160,511]),(772,list(range(0,1816,50)))]:
 v=c.VideoCapture(path(i));a=[]
 for j in ns:
  v.set(1,j);f=v.read()[1]
  if i==772:a.append(c.resize(f,(155,116)))
  else:c.imwrite(f'f{j}.jpg',c.resize(f,None,fx=.58,fy=.58))
 if a:c.imwrite('overview.jpg',np.vstack([np.hstack((a+a)[k:k+8]) for k in range(0,len(a),8)]))
