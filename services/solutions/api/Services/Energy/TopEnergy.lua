-- KEYS[1]: one user's top balance; optional KEYS[2]: one view session.
-- ARGV: operation, capacity, refill interval (ms), amount, view TTL (ms).
-- All mutations, including view deduplication, run on the same standalone Redis.
local operation = ARGV[1]
local capacity = tonumber(ARGV[2])
local interval = tonumber(ARGV[3])
local amount = tonumber(ARGV[4])
local viewTtl = tonumber(ARGV[5])
if (operation ~= 'status' and operation ~= 'spend' and operation ~= 'refund')
   or not capacity or capacity < 1 or not interval or interval < 1
   or not amount or amount < 1 or amount > capacity
   or (#KEYS == 2 and (operation ~= 'spend' or not viewTtl or viewTtl < 1)) then
    return redis.error_reply('Invalid energy operation')
end
local time = redis.call('TIME')
local now = tonumber(time[1]) * 1000 + math.floor(tonumber(time[2]) / 1000)
local remaining = capacity
local last = now
local current = redis.call('GET', KEYS[1])
if current then
    local tokens, stamp = string.match(current, '^(%d+):(%d+)$')
    if not tokens or not stamp then return redis.error_reply('Invalid energy state') end
    remaining = math.min(capacity, tonumber(tokens))
    last = tonumber(stamp)
    if remaining < capacity and now >= last + interval then
        local restored = math.floor((now - last) / interval)
        remaining = math.min(capacity, remaining + restored)
        last = last + restored * interval
    end
end
local accepted = 1
local rememberView = false
if operation == 'spend' then
    if #KEYS == 2 and redis.call('EXISTS', KEYS[2]) == 1 then
        -- Pagination and retries of an admitted view must not charge again.
    elseif remaining < amount then
        accepted = 0
    else
        if remaining == capacity then last = now end
        remaining = remaining - amount
        rememberView = #KEYS == 2
    end
elseif operation == 'refund' then
    remaining = math.min(capacity, remaining + amount)
end
local nextRefill = now
local retry = 0
if remaining == capacity then
    redis.call('DEL', KEYS[1])
else
    nextRefill = last + interval
    retry = math.max(1, math.ceil((nextRefill - now) / 1000))
    local ttl = math.max(1, last + (capacity - remaining) * interval - now)
    redis.call('SET', KEYS[1], string.format('%d:%.0f', remaining, last), 'PX', ttl)
end
if rememberView then redis.call('SET', KEYS[2], '1', 'PX', viewTtl) end
return {accepted, remaining, retry, nextRefill}
