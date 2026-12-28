from new import *
for i,ns in [(768,range(0,320,5)),(772,[320,710,980,1440,1790])]:
 v=c.VideoCapture(path(i));a=[]
 for j in ns:
  v.set(1,j);f=v.read()[1]
  if i==768:a.append(c.resize(f[193:383,289:479],(65,65)))
  else:c.imwrite(f'f{j}.jpg',c.resize(f,(512,384)))
 if a:c.imwrite('marks.jpg',np.vstack([np.hstack(a[k:k+8]) for k in range(0,len(a),8)]))
