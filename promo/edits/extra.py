from scan import *
for i,nums in [(7,[108,109,110,126,128,138,139,140,178,191,202,208,241,242,243,258,259,260,276,277,278,425]),(9,[124,126,135,150,155,161,165,175,181,182,242,268,285,318,337,438,495,515,524,528,531,535])]:
 v=c.VideoCapture(path(i));a=[]
 for j in nums:
  v.set(1,j);f=v.read()[1];f=c.resize(f[262:762] if i==7 else f,(130,118));c.putText(f,str(j),(1,11),0,.35,(0,255,255));a.append(f)
 c.imwrite('x%d.jpg'%i,np.vstack([np.hstack(a[k:k+11]) for k in range(0,len(a),11)]))
