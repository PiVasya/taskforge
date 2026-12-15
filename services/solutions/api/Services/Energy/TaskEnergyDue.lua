-- Reserve a bounded batch of due LOCAL receipts for reconciliation of committed results.
-- A crashed reader leaves the entries eligible for the next recovery cycle.
local time = redis.call('TIME')
local now = tonumber(time[1]) * 1000 + math.floor(tonumber(time[2]) / 1000)
local ids = redis.call('ZRANGEBYSCORE', KEYS[1], '-inf', now, 'LIMIT', 0, 64)
local result = {}
for _, id in ipairs(ids) do
    local receipt = redis.call('GET', 'energy:tasks:receipt:' .. id)
    if receipt and string.match(receipt, ':submission:charged$') then
        redis.call('ZADD', KEYS[1], now + 60000, id)
        table.insert(result, id)
        table.insert(result, receipt)
    else
        redis.call('ZREM', KEYS[1], id)
    end
end
return result
