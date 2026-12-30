client_max_body_size 134283264;
client_body_timeout 120s;
proxy_request_buffering off;
proxy_send_timeout 120s;
proxy_read_timeout 450s;
include /etc/storecms/proxy.inc;
