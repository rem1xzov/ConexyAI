# Included in http context after the application servers (loopback health check).
server {
    listen 80;
    server_name conexy.ru www.conexy.ru;
    access_log /var/log/nginx/access.log conexy_redacted;
    location /.well-known/acme-challenge/ { root /usr/share/nginx/html; }
    location / { return 308 https://$host$request_uri; }
}

server {
    listen 443 ssl;
    http2 on;
    server_name conexy.ru www.conexy.ru;
    ssl_certificate /etc/letsencrypt/live/conexyai.ru/fullchain.pem;
    ssl_certificate_key /etc/letsencrypt/live/conexyai.ru/privkey.pem;
    ssl_protocols TLSv1.2 TLSv1.3;
    access_log /var/log/nginx/access.log conexy_redacted;
    add_header Strict-Transport-Security "max-age=31536000; includeSubDomains" always;
    add_header Referrer-Policy no-referrer always;
    add_header X-Content-Type-Options nosniff always;
    add_header X-Frame-Options DENY always;
    add_header Cache-Control no-store always;
    add_header Content-Security-Policy "default-src 'none'; script-src 'self'; style-src 'self'; img-src 'self'; base-uri 'none'; form-action 'none'; frame-ancestors 'none'" always;
    root /usr/share/nginx/showcase;

    location /.well-known/acme-challenge/ { root /usr/share/nginx/html; }
    location = / {
        if ($request_method !~ ^(GET|HEAD)$) { return 405; }
        # Preserve old payment returns, Pod invites and auth queries on the app.
        if ($args != "") { return 302 https://conexyai.ru/$is_args$args; }
        try_files /index.html =404;
    }
    location ~ ^/showcase\.(css|js)$ { try_files $uri =404; }

    # No blanket proxy. Keep the original host, body and backend validation.
    location ~ ^/api/(auth/domain/(start|consume)|payments/webhook)$ {
        if ($request_uri !~ "^/api/(auth/domain/(start|consume)|payments/webhook)([?]|$)") { return 404; }
        set $backend_legacy "http://backend:8080";
        proxy_pass $backend_legacy$request_uri;
        proxy_http_version 1.1;
        proxy_set_header Host $host;
        proxy_set_header X-Real-IP $remote_addr;
        proxy_set_header X-Forwarded-For $proxy_add_x_forwarded_for;
        proxy_set_header X-Forwarded-Proto $scheme;
        proxy_read_timeout 120s;
        proxy_send_timeout 120s;
    }
    location /api/ { return 404; }
    location /hubs/ { return 404; }
    location / {
        if ($request_method !~ ^(GET|HEAD)$) { return 405; }
        return 302 https://conexyai.ru$request_uri;
    }
}
